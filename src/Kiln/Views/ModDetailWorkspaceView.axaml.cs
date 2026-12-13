using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using DecompObserver.Models;
using DecompObserver.Services;

namespace DecompObserver.Views;

public partial class ModDetailWorkspaceView : UserControl
{
    public const string SubTabFiles = "files";
    public const string SubTabScope = "scope";
    public const string SubTabTunables = "tunables";
    public const string SubTabSnapshots = "snapshots";

    private enum ActiveModalMode
    {
        None,
        LogSnapshot,
        Consolidate,
        RestoreSnapshot
    }

    private WorkspaceRegistryService _registry = new();
    private ModProjectEntry? _project;
    private ModDiffSummary _diff = new();
    private ModSnapshotStoreStats _storeStats = new();
    private ModTunablesDocument _tunablesDoc = new();
    private ModSdkContract? _activeContract;
    private string _activeSubTab = SubTabFiles;

    private string? _selectedEditorFileFull;
    private string? _selectedEditorRelative;
    private string _loadedEditorText = "";

    private readonly List<(ModTunableDef Def, Func<string> Getter)> _tunableEditors = [];
    private readonly HashSet<string> _expandedBlueprintIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _expandedCustomKeys = new(StringComparer.OrdinalIgnoreCase);
    private ActiveModalMode _modalMode = ActiveModalMode.None;
    private string? _pendingRestoreSnapshotId;

    public event Action? ProjectChanged;
    public event Action<ModProjectEntry>? OpenVanillaRequested;

    public string? ActiveModId => _project?.Id;
    public string ActiveSubTab => _activeSubTab;

    public ModDetailWorkspaceView()
    {
        InitializeComponent();
        UpdateSubTabVisuals();
    }

    public void Bind(WorkspaceRegistryService registry, ModProjectEntry project)
    {
        if (!string.Equals(_project?.Id, project.Id, StringComparison.OrdinalIgnoreCase))
        {
            _expandedBlueprintIds.Clear();
            _expandedCustomKeys.Clear();
        }
        _registry = registry;
        _project = project;
        RefreshAll();
    }

    public void RefreshAll()
    {
        if (_project is null) return;

        GolemWorkspaceConfig cfg = _registry.LoadConfig();
        ModProjectEntry? fresh = cfg.ModProjects.FirstOrDefault(m =>
            string.Equals(m.Id, _project.Id, StringComparison.OrdinalIgnoreCase));
        if (fresh is not null)
        {
            _project = fresh;
        }

        _diff = ModWorkspaceService.ComputeLiveDiff(_project);
        _storeStats = ModWorkspaceService.GetSnapshotStoreStats(_project);
        _tunablesDoc = ModWorkspaceService.LoadTunables(_project);
        _activeContract = CommunityPortService.LoadModContract(_project);

        RenderHeader();
        RenderCommunityContractBanner();
        RenderStalenessBanner(cfg.ModSnapshotStalenessDays);
        RenderFilesTab();
        RenderScopeTab();
        RenderTunablesTab();
        RenderSnapshotsTab();
        UpdateSubTabVisuals();
    }

    public void SetHasVanillaPage(bool hasVanilla)
    {
        if (VanillaNavBtn is null) return;
        VanillaNavBtn.IsVisible = hasVanilla;
        VanillaNavBtn.IsEnabled = hasVanilla;
        bool isConsolePort = _project is not null
            && string.Equals(_project.Origin, ModOriginIds.ConsolePort, StringComparison.OrdinalIgnoreCase);
        ToolTip.SetTip(VanillaNavBtn, hasVanilla
            ? (isConsolePort ? "Open PC Port page for this game" : "Open Vanilla / PC Port page for this game")
            : null);
    }

    private void OnVanillaPillClicked(object? sender, RoutedEventArgs e)
    {
        if (_project is not null)
        {
            OpenVanillaRequested?.Invoke(_project);
        }
    }

    public void SelectSubTab(string subTab)
    {
        _activeSubTab = subTab switch
        {
            SubTabScope => SubTabScope,
            SubTabTunables => SubTabTunables,
            SubTabSnapshots => SubTabSnapshots,
            _ => SubTabFiles
        };
        UpdateSubTabVisuals();
    }

    private void UpdateSubTabVisuals()
    {
        FilesTabPanel.IsVisible = _activeSubTab == SubTabFiles;
        ScopeTabPanel.IsVisible = _activeSubTab == SubTabScope;
        TunablesTabPanel.IsVisible = _activeSubTab == SubTabTunables;
        SnapshotsTabPanel.IsVisible = _activeSubTab == SubTabSnapshots;

        IBrush activeBg = ParseBrush("#1E2230", "#1E2230");
        IBrush activeBorder = ParseBrush("#A855F7", "#A855F7");
        IBrush idleBg = ParseBrush("#0D0F14", "#0D0F14");
        IBrush idleBorder = ParseBrush("#222634", "#222634");
        IBrush activeFg = ParseBrush("#FFFFFF", "#FFFFFF");
        IBrush idleFg = ParseBrush("#94A3B8", "#94A3B8");

        void StyleTab(Button btn, TextBlock tb, bool active)
        {
            btn.Background = active ? activeBg : idleBg;
            btn.BorderBrush = active ? activeBorder : idleBorder;
            tb.Foreground = active ? activeFg : idleFg;
        }

        StyleTab(TabFilesBtn, TabFilesText, _activeSubTab == SubTabFiles);
        StyleTab(TabScopeBtn, TabScopeText, _activeSubTab == SubTabScope);
        StyleTab(TabTunablesBtn, TabTunablesText, _activeSubTab == SubTabTunables);
        StyleTab(TabSnapshotsBtn, TabSnapshotsText, _activeSubTab == SubTabSnapshots);
    }

    private void RenderHeader()
    {
        if (_project is null) return;
        ModTitleText.Text = _project.Title;

        bool isConsolePort = string.Equals(_project.Origin, ModOriginIds.ConsolePort, StringComparison.OrdinalIgnoreCase);
        if (VanillaNavBadgeText is not null)
        {
            VanillaNavBadgeText.Text = isConsolePort ? "PC PORT" : "VANILLA";
        }
        if (ModdedBadgeText is not null)
        {
            ModdedBadgeText.Text = isConsolePort ? "MODS" : "MODDED";
        }
        LaunchModdedBtn.Content = isConsolePort ? "Launch Game" : "Launch Modded";

        bool canLaunch = _project.Origin is not (ModOriginIds.Patcher or ModOriginIds.Collection);
        LaunchModdedBtn.IsEnabled = canLaunch && Directory.Exists(_project.ModdedPath);

        TabFilesText.Text = $"Changed Files ({_diff.TotalChangedCount}) & Favorites ({_project.FavoriteFiles.Count})";
        int bpCount = _project.BlueprintIds.Count;
        int customCount = _project.CustomScopeNotes.Count;
        TabScopeText.Text = (bpCount > 0 || customCount > 0)
            ? $"Blueprints & Scope ({bpCount} + {customCount})"
            : "Blueprints & Scope";
        TabTunablesText.Text = _tunablesDoc.Tunables.Count > 0
            ? $"Tunables ({_tunablesDoc.Tunables.Count})"
            : "Tunables";
        TabSnapshotsText.Text = _storeStats.SnapshotCount > 0
            ? $"Snapshots ({_storeStats.SnapshotCount})"
            : "Snapshots";
    }

    private void RenderCommunityContractBanner()
    {
        if (_project is null)
        {
            CommunityContractBanner.IsVisible = false;
            return;
        }

        bool isSdk = string.Equals(_project.Origin, ModOriginIds.CommunitySdkMod, StringComparison.OrdinalIgnoreCase)
            || _activeContract is not null;
        bool isRecomp = string.Equals(_project.Origin, ModOriginIds.CommunityRecompMod, StringComparison.OrdinalIgnoreCase);
        if (!isSdk && !isRecomp)
        {
            CommunityContractBanner.IsVisible = false;
            return;
        }

        CommunityContractBanner.IsVisible = true;
        ValidateContractBtn.IsVisible = isSdk;
        EditContractBtn.IsVisible = isSdk;

        if (isSdk)
        {
            CommunityContractTitleText.Text = "OFFICIAL MOD SDK CONTRACT";
            CommunityWorkflowPromptBtn.Content = "Copy 'Appraise Port SDK' Prompt";
            if (_activeContract is not null)
            {
                string root = CommunityPortService.ResolveEffectiveModRoot(_project, _activeContract);
                string ext = string.IsNullOrWhiteSpace(_activeContract.PackageExtension) ? ".zip" : _activeContract.PackageExtension;
                string reqs = _activeContract.RequiredFiles.Count > 0 ? string.Join(", ", _activeContract.RequiredFiles) : "none";
                ModContractValidationResult val = CommunityPortService.ValidateModContract(_project, _activeContract, _diff);
                string stateText = val.IsValid
                    ? $"Valid ({val.MatchedFiles.Count} file(s) staged)"
                    : string.Join(" · ", val.Errors);
                CommunityContractSummaryText.Text =
                    $"Target: '{root}/' · Output: {ext} · Required: {reqs} · Status: {stateText}";
                CommunityContractBanner.BorderBrush = ParseBrush(val.IsValid ? "#1E3A4A" : "#B45309", "#1E3A4A");
            }
            else
            {
                CommunityContractSummaryText.Text =
                    "No workshop/mod_contract.json found yet. Click 'Edit mod_contract.json' or copy the 'Appraise Port SDK' prompt to generate it.";
                CommunityContractBanner.BorderBrush = ParseBrush("#B45309", "#B45309");
            }
        }
        else
        {
            CommunityContractTitleText.Text = "COMMUNITY RECOMP WORKFLOW (TARGETED RE)";
            CommunityWorkflowPromptBtn.Content = "Copy 'Targeted RE & Mod' Prompt";
            string sdkStatus = !string.IsNullOrWhiteSpace(_project.ReferenceSdkPath ?? _project.DecompPath)
                ? $"Attached Decomp/Ref SDK: '{Path.GetFileName((_project.ReferenceSdkPath ?? _project.DecompPath)!.TrimEnd(Path.DirectorySeparatorChar))}'"
                : "No Decomp SDK attached (on-demand targeted function lifting available)";
            string approachDesc = string.Equals(_project.ModApproach, ModApproachIds.BinaryOverride, StringComparison.OrdinalIgnoreCase)
                ? "Binary / Proxy Override (MinHook + asset overrides)"
                : "Source Fork + Targeted RE (modify & rebuild recomp)";
            CommunityContractSummaryText.Text = $"{approachDesc} · {sdkStatus}";
            CommunityContractBanner.BorderBrush = ParseBrush("#78350F", "#78350F");
        }
    }

    private void OnValidateContractClicked(object? sender, RoutedEventArgs e)
    {
        if (_project is null) return;
        _diff = ModWorkspaceService.ComputeLiveDiff(_project);
        _activeContract = CommunityPortService.LoadModContract(_project);
        if (_activeContract is null)
        {
            SetStatus("No workshop/mod_contract.json found — create one or run 'Appraise Port SDK'.", isError: true);
            RenderCommunityContractBanner();
            return;
        }
        ModContractValidationResult res = CommunityPortService.ValidateModContract(_project, _activeContract, _diff);
        RenderCommunityContractBanner();
        if (res.IsValid)
        {
            SetStatus($"Contract valid: {res.MatchedFiles.Count} file(s) staged under target mod root.");
        }
        else
        {
            SetStatus(string.Join(" | ", res.Errors), isError: true);
        }
    }

    private void OnEditContractClicked(object? sender, RoutedEventArgs e)
    {
        if (_project is null) return;
        if (!File.Exists(CommunityPortService.GetContractPath(_project)))
        {
            CommunityPortService.EnsureSdkWorkspaceFiles(_project);
            _activeContract = CommunityPortService.LoadModContract(_project);
        }
        SelectSubTab(SubTabFiles);
        RenderFilesTab();
        OpenFileInEditor("workshop/" + CommunityPortService.ContractFileName, CommunityPortService.GetContractPath(_project));
    }

    private async void OnCopyCommunityWorkflowPromptClicked(object? sender, RoutedEventArgs e)
    {
        if (_project is null) return;
        string? notes = null;
        try { notes = _registry.GetLlmNotes(); } catch { }

        bool isSdk = string.Equals(_project.Origin, ModOriginIds.CommunitySdkMod, StringComparison.OrdinalIgnoreCase);
        string prompt = isSdk
            ? FullRunPromptService.BuildAppraisePortSdkPrompt(_project, _registry.GolemRoot, notes)
            : FullRunPromptService.BuildModPrompt(_project, _diff, _registry.GolemRoot, new ToolchainManagerService(), notes);

        try
        {
            TopLevel? top = TopLevel.GetTopLevel(this);
            if (top?.Clipboard is not null)
            {
                await top.Clipboard.SetTextAsync(prompt);
                SetStatus(isSdk
                    ? "Copied 'Appraise Port SDK' prompt to clipboard — paste into your AI agent."
                    : "Copied 'Targeted RE & Mod' prompt to clipboard.");
            }
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, isError: true);
        }
    }

    private void RenderStalenessBanner(int thresholdDays)
    {
        if (_project is null)
        {
            StalenessBannerBorder.IsVisible = false;
            return;
        }
        ModStalenessInfo stale = ModWorkspaceService.CheckStaleness(_project, _diff, thresholdDays);
        StalenessBannerBorder.IsVisible = stale.IsStale;
        StalenessBannerText.Text = stale.Message;
    }

    private void RenderFilesTab()
    {
        if (_project is null) return;

        FavoritesListPanel.Children.Clear();
        ChangesListPanel.Children.Clear();
        WorkshopListPanel.Children.Clear();

        FavoritesHeaderText.Text = $"FAVORITES ({_project.FavoriteFiles.Count})";
        if (_project.FavoriteFiles.Count == 0)
        {
            FavoritesListPanel.Children.Add(MakeMutedRow("No pinned files yet — click ★ on any file."));
        }
        else
        {
            foreach (string favRel in _project.FavoriteFiles.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                string full = ResolveFavoriteOrModPath(favRel);
                FavoritesListPanel.Children.Add(BuildFileRowButton(favRel, full, "~", "#FBBF24", isFavorite: true));
            }
        }

        var listedDeltaFullPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ChangesHeaderText.Text = !string.IsNullOrWhiteSpace(_diff.DiffSource)
            && !string.Equals(_diff.DiffSource, "None", StringComparison.OrdinalIgnoreCase)
            ? $"LIVE DELTA ({_diff.DiffSource.ToUpperInvariant()}) · {_diff.TotalChangedCount} FILE(S) ({_diff.ScanDurationMs} ms)"
            : $"LIVE DELTA · {_diff.TotalChangedCount} FILE(S) ({_diff.ScanDurationMs} ms)";
        if (_diff.IsVanillaMissing || _diff.IsModdedMissing)
        {
            ChangesListPanel.Children.Add(MakeMutedRow(
                _diff.IsVanillaMissing && _diff.IsModdedMissing
                    ? "Vanilla & Modded folders not configured for this entry."
                    : (_diff.IsVanillaMissing ? "Vanilla baseline folder not found." : "Modded folder not found.")));
        }
        else if (_diff.Changes.Count == 0)
        {
            string emptyMsg = _diff.DiffSource switch
            {
                "None" => "Standalone workspace (no separate Vanilla folder, Git repo, or mods_manifest.json).",
                "Git" => "Working tree matches Git HEAD (excluding preserved paths).",
                _ => "Modded matches Vanilla (excluding User Data/)."
            };
            ChangesListPanel.Children.Add(MakeMutedRow(emptyMsg));
        }
        else
        {
            foreach (ModFileDiffEntry ch in _diff.Changes.Take(250))
            {
                (string badge, string hex) = ch.Kind switch
                {
                    ModFileChangeKind.Added => ("+", "#34D399"),
                    ModFileChangeKind.Deleted => ("-", "#F87171"),
                    _ => ("~", "#60A5FA")
                };
                string full = Path.Combine(_project.ModdedPath, ch.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                try { listedDeltaFullPaths.Add(Path.GetFullPath(full)); } catch { }
                ChangesListPanel.Children.Add(BuildFileRowButton(ch.RelativePath, full, badge, hex, ch.IsFavorite, ch.ModdedSizeBytes));
            }
        }

        var workshopFiles = EnumerateWorkshopFiles(_project.WorkshopPath)
            .Where(wf =>
            {
                try { return !listedDeltaFullPaths.Contains(Path.GetFullPath(wf.FullPath)); }
                catch { return true; }
            })
            .ToList();
        WorkshopHeaderText.Text = $"WORKSHOP FILES ({workshopFiles.Count})";
        if (workshopFiles.Count == 0)
        {
            WorkshopListPanel.Children.Add(MakeMutedRow(
                listedDeltaFullPaths.Count > 0
                    ? "All mod files are listed in Live Delta above."
                    : "No files in workshop/src, tools, or docs yet."));
        }
        else
        {
            foreach ((string relDisplay, string full, long len) in workshopFiles.Take(200))
            {
                bool isFav = _project.FavoriteFiles.Any(f => string.Equals(f, relDisplay, StringComparison.OrdinalIgnoreCase));
                WorkshopListPanel.Children.Add(BuildFileRowButton(relDisplay, full, "W", "#38BDF8", isFav, len));
            }
        }
    }

    private Control BuildFileRowButton(
        string relPath,
        string fullPath,
        string badgeText,
        string badgeHex,
        bool isFavorite,
        long sizeBytes = 0)
    {
        bool selected = !string.IsNullOrWhiteSpace(_selectedEditorFileFull)
            && string.Equals(_selectedEditorFileFull, fullPath, StringComparison.OrdinalIgnoreCase);

        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(new Border
        {
            Background = ParseBrush("#1A1F2E", "#1A1F2E"),
            BorderBrush = ParseBrush(badgeHex, "#60A5FA"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Width = 20,
            Height = 20,
            Margin = new Thickness(0, 0, 6, 0),
            Child = new TextBlock
            {
                Text = badgeText,
                FontSize = 10.5,
                FontWeight = FontWeight.Bold,
                Foreground = ParseBrush(badgeHex, "#60A5FA"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        });

        var pathTb = new TextBlock
        {
            Text = relPath,
            FontSize = 11.5,
            Foreground = ParseBrush("#E2E8F0", "#E2E8F0"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(pathTb, 1);
        row.Children.Add(pathTb);

        var starBtn = new Button
        {
            Classes = { "chromeBtn" },
            Content = isFavorite ? "★" : "☆",
            Foreground = ParseBrush(isFavorite ? "#FBBF24" : "#64748B", "#64748B"),
            MinWidth = 24,
            Height = 24,
            Padding = new Thickness(2, 0),
            FontSize = 13
        };
        string capRel = relPath;
        starBtn.Click += (_, ev) =>
        {
            ev.Handled = true;
            ToggleFavorite(capRel);
        };
        Grid.SetColumn(starBtn, 2);
        row.Children.Add(starBtn);

        var btn = new Button
        {
            Classes = { "stepCardBtn" },
            Content = new Border
            {
                Background = ParseBrush(selected ? "#1E2230" : "#151822", "#151822"),
                BorderBrush = ParseBrush(selected ? "#A855F7" : "#202432", "#202432"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(7, 5),
                Child = row
            }
        };
        string tip = sizeBytes > 0 ? $"{fullPath} ({ToolchainManagerService.FormatBytes(sizeBytes)})" : fullPath;
        ToolTip.SetTip(btn, tip);

        string capFull = fullPath;
        btn.Click += (_, _) => OpenFileInEditor(capRel, capFull);
        return btn;
    }

    private void OpenFileInEditor(string relPath, string fullPath)
    {
        if (_project is null) return;
        _selectedEditorRelative = relPath;
        _selectedEditorFileFull = fullPath;

        EditorPathText.Text = relPath;
        EditorFavoriteBtn.IsVisible = true;
        bool isFav = _project.FavoriteFiles.Any(f => string.Equals(f, relPath, StringComparison.OrdinalIgnoreCase));
        EditorFavoriteBtn.Content = isFav ? "★ Unstar" : "☆ Favorite";
        EditorRevealBtn.IsVisible = File.Exists(fullPath);

        if (!File.Exists(fullPath))
        {
            EditorTextBox.IsVisible = false;
            EditorSaveBtn.IsVisible = false;
            EditorRevertBtn.IsVisible = false;
            EditorPlaceholderBorder.IsVisible = true;
            EditorPlaceholderText.Text = "File does not exist in Modded/ (deleted relative to Vanilla).";
            EditorMetaText.Text = fullPath;
            RenderFilesTab();
            return;
        }

        if (!ModWorkspaceService.IsEditableTextFile(fullPath))
        {
            long len = new FileInfo(fullPath).Length;
            EditorTextBox.IsVisible = false;
            EditorSaveBtn.IsVisible = false;
            EditorRevertBtn.IsVisible = false;
            EditorPlaceholderBorder.IsVisible = true;
            EditorPlaceholderText.Text = $"Binary or large file ({ToolchainManagerService.FormatBytes(len)}) — use Reveal to open it with an external tool.";
            EditorMetaText.Text = fullPath;
            RenderFilesTab();
            return;
        }

        _loadedEditorText = File.ReadAllText(fullPath);
        EditorTextBox.Text = _loadedEditorText;
        EditorTextBox.IsVisible = true;
        EditorPlaceholderBorder.IsVisible = false;
        EditorSaveBtn.IsVisible = true;
        EditorRevertBtn.IsVisible = true;
        EditorMetaText.Text = $"{fullPath} · {ToolchainManagerService.FormatBytes(new FileInfo(fullPath).Length)}";
        RenderFilesTab();
    }

    private void ToggleFavorite(string relPath)
    {
        if (_project is null) return;
        int existing = _project.FavoriteFiles.FindIndex(f => string.Equals(f, relPath, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0)
        {
            _project.FavoriteFiles.RemoveAt(existing);
        }
        else
        {
            _project.FavoriteFiles.Add(relPath);
        }
        ModWorkspaceService.SaveModProject(_registry, _project);
        if (string.Equals(_selectedEditorRelative, relPath, StringComparison.OrdinalIgnoreCase))
        {
            bool isFav = existing < 0;
            EditorFavoriteBtn.Content = isFav ? "★ Unstar" : "☆ Favorite";
        }
        RenderHeader();
        RenderFilesTab();
        ProjectChanged?.Invoke();
    }

    private void RenderTunablesTab()
    {
        TunablesListPanel.Children.Clear();
        _tunableEditors.Clear();
        SaveTunablesBtn.IsEnabled = _tunablesDoc.Tunables.Count > 0;

        if (_tunablesDoc.Tunables.Count == 0)
        {
            TunablesListPanel.Children.Add(new Border
            {
                Background = ParseBrush("#0D0F14", "#0D0F14"),
                BorderBrush = ParseBrush("#202432", "#202432"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(18, 16),
                Child = new StackPanel
                {
                    Spacing = 6,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = "No Tunables Registered Yet",
                            FontSize = 13,
                            FontWeight = FontWeight.Bold,
                            Foreground = ParseBrush("#F8FAFC", "#F8FAFC")
                        }
                    }
                }
            });
            return;
        }

        foreach (IGrouping<string, ModTunableDef> group in _tunablesDoc.Tunables
            .GroupBy(t => string.IsNullOrWhiteSpace(t.Group) ? "General" : t.Group.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            var groupPanel = new StackPanel { Spacing = 8 };
            groupPanel.Children.Add(new TextBlock
            {
                Text = group.Key.ToUpperInvariant(),
                FontSize = 10.5,
                FontWeight = FontWeight.Bold,
                LetterSpacing = 0.8,
                Foreground = ParseBrush("#C084FC", "#C084FC")
            });

            foreach (ModTunableDef t in group)
            {
                groupPanel.Children.Add(BuildTunableRow(t));
            }

            TunablesListPanel.Children.Add(new Border
            {
                Background = ParseBrush("#13151D", "#13151D"),
                BorderBrush = ParseBrush("#252834", "#252834"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 10),
                Child = groupPanel
            });
        }
    }

    private Control BuildTunableRow(ModTunableDef t)
    {
        string type = (t.Type ?? "number").Trim().ToLowerInvariant();
        string curVal = t.CurrentValue ?? t.DefaultValue ?? "";

        var rowGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("240,*,Auto"),
            VerticalAlignment = VerticalAlignment.Center
        };

        var labelStack = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        labelStack.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(t.Label) ? t.Key : t.Label,
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ParseBrush("#F8FAFC", "#F8FAFC")
        });
        labelStack.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(t.Description) ? $"{t.File} · {t.Key}" : t.Description,
            FontSize = 10.5,
            Foreground = ParseBrush("#64748B", "#64748B"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(labelStack, 0);
        rowGrid.Children.Add(labelStack);

        Func<string> getter;
        if (type == "bool")
        {
            bool parsed = bool.TryParse(curVal, out bool bVal) && bVal;
            var cb = new CheckBox
            {
                IsChecked = parsed,
                Content = parsed ? "Enabled" : "Disabled",
                VerticalAlignment = VerticalAlignment.Center
            };
            cb.IsCheckedChanged += (_, _) => cb.Content = cb.IsChecked == true ? "Enabled" : "Disabled";
            getter = () => (cb.IsChecked == true) ? "true" : "false";
            Grid.SetColumn(cb, 1);
            rowGrid.Children.Add(cb);
        }
        else if (type is "number" or "int")
        {
            double min = t.Min;
            double max = t.Max > t.Min ? t.Max : t.Min + 100.0;
            double step = t.Step > 0 ? t.Step : (type == "int" ? 1.0 : 0.1);
            double init = double.TryParse(curVal, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv)
                ? dv
                : min;

            var numBox = new TextBox
            {
                Width = 84,
                Text = type == "int"
                    ? ((long)Math.Round(init)).ToString(CultureInfo.InvariantCulture)
                    : init.ToString("0.###", CultureInfo.InvariantCulture),
                Background = ParseBrush("#0D0F14", "#0D0F14"),
                Foreground = ParseBrush("#F8FAFC", "#F8FAFC"),
                BorderBrush = ParseBrush("#272A35", "#272A35"),
                CornerRadius = new CornerRadius(6),
                FontSize = 11.5,
                Padding = new Thickness(8, 4),
                MinHeight = 28
            };
            var slider = new Slider
            {
                Minimum = min,
                Maximum = max,
                Value = Math.Clamp(init, min, max),
                TickFrequency = step,
                IsSnapToTickEnabled = true,
                VerticalAlignment = VerticalAlignment.Center
            };
            bool syncing = false;
            slider.ValueChanged += (_, args) =>
            {
                if (syncing) return;
                syncing = true;
                numBox.Text = type == "int"
                    ? ((long)Math.Round(args.NewValue)).ToString(CultureInfo.InvariantCulture)
                    : args.NewValue.ToString("0.###", CultureInfo.InvariantCulture);
                syncing = false;
            };
            numBox.TextChanged += (_, _) =>
            {
                if (syncing) return;
                if (double.TryParse(numBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double nv))
                {
                    syncing = true;
                    slider.Value = Math.Clamp(nv, min, max);
                    syncing = false;
                }
            };

            var editGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                Margin = new Thickness(0, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            slider.Margin = new Thickness(0, 0, 10, 0);
            Grid.SetColumn(slider, 0);
            Grid.SetColumn(numBox, 1);
            editGrid.Children.Add(slider);
            editGrid.Children.Add(numBox);

            getter = () => (numBox.Text ?? "").Trim();
            Grid.SetColumn(editGrid, 1);
            rowGrid.Children.Add(editGrid);
        }
        else
        {
            var tb = new TextBox
            {
                Text = curVal,
                Background = ParseBrush("#0D0F14", "#0D0F14"),
                Foreground = ParseBrush("#F8FAFC", "#F8FAFC"),
                BorderBrush = ParseBrush("#272A35", "#272A35"),
                CornerRadius = new CornerRadius(6),
                FontSize = 11.5,
                Padding = new Thickness(8, 4),
                MinHeight = 28
            };
            getter = () => tb.Text ?? "";
            Grid.SetColumn(tb, 1);
            rowGrid.Children.Add(tb);
        }

        _tunableEditors.Add((t, getter));

        var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        var applyBtn = new Button
        {
            Classes = { "secondaryPillBtn" },
            Content = "Apply",
            MinHeight = 26,
            Padding = new Thickness(10, 2),
            FontSize = 11
        };
        ModTunableDef capDef = t;
        Func<string> capGetter = getter;
        applyBtn.Click += (_, _) =>
        {
            if (_project is null) return;
            try
            {
                ModWorkspaceService.ApplyTunableValue(_project, capDef, capGetter());
                SetStatus($"Applied '{capDef.Label}' = {capGetter()}");
                RefreshAll();
                ProjectChanged?.Invoke();
            }
            catch (Exception ex)
            {
                SetStatus(ex.Message, isError: true);
            }
        };
        btns.Children.Add(applyBtn);

        if (!string.IsNullOrWhiteSpace(t.DefaultValue))
        {
            var resetBtn = new Button
            {
                Classes = { "secondaryPillBtn" },
                Content = "Reset",
                MinHeight = 26,
                Padding = new Thickness(9, 2),
                FontSize = 11
            };
            resetBtn.Click += (_, _) =>
            {
                if (_project is null) return;
                try
                {
                    ModWorkspaceService.ApplyTunableValue(_project, capDef, capDef.DefaultValue!);
                    SetStatus($"Reset '{capDef.Label}' to {capDef.DefaultValue}");
                    RefreshAll();
                    ProjectChanged?.Invoke();
                }
                catch (Exception ex)
                {
                    SetStatus(ex.Message, isError: true);
                }
            };
            btns.Children.Add(resetBtn);
        }

        Grid.SetColumn(btns, 2);
        rowGrid.Children.Add(btns);
        return rowGrid;
    }

    private void RenderSnapshotsTab()
    {
        SnapshotsSummaryText.Text =
            $"{_storeStats.SnapshotCount} snapshot(s) · {_storeStats.BlobCount} deduplicated blob(s) · {ToolchainManagerService.FormatBytes(_storeStats.ObjectsBytes)} stored";

        SnapshotsListPanel.Children.Clear();
        if (_storeStats.Snapshots.Count == 0)
        {
            SnapshotsListPanel.Children.Add(MakeMutedRow("No snapshots saved yet. Click 'Log Snapshot' to save a checkpoint of your current delta."));
            return;
        }

        foreach (ModSnapshotManifest snap in _storeStats.Snapshots)
        {
            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                VerticalAlignment = VerticalAlignment.Center
            };

            var info = new StackPanel { Spacing = 3, Margin = new Thickness(0, 0, 12, 0) };
            info.Children.Add(new TextBlock
            {
                Text = snap.Name,
                FontSize = 13,
                FontWeight = FontWeight.Bold,
                Foreground = ParseBrush("#F8FAFC", "#F8FAFC")
            });
            string ts = DateTime.TryParse(snap.CreatedAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime dt)
                ? dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                : snap.CreatedAtUtc;
            string meta = $"{ts} · {snap.FileCount} file(s) · {ToolchainManagerService.FormatBytes(snap.TotalBytes)}";
            if (!string.IsNullOrWhiteSpace(snap.Note))
            {
                meta += $" · {snap.Note}";
            }
            info.Children.Add(new TextBlock
            {
                Text = meta,
                FontSize = 11.5,
                Foreground = ParseBrush("#94A3B8", "#94A3B8"),
                TextWrapping = TextWrapping.Wrap
            });
            Grid.SetColumn(info, 0);
            grid.Children.Add(info);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            var restoreBtn = new Button
            {
                Classes = { "secondaryPillBtn" },
                BorderBrush = ParseBrush("#3B82F6", "#3B82F6"),
                Foreground = ParseBrush("#93C5FD", "#93C5FD"),
                Content = "Restore",
                MinHeight = 28,
                Padding = new Thickness(10, 3),
                FontSize = 11
            };
            ModSnapshotManifest capSnap = snap;
            restoreBtn.Click += (_, _) => OpenRestoreConfirmModal(capSnap);
            actions.Children.Add(restoreBtn);

            var delBtn = new Button
            {
                Classes = { "secondaryPillBtn" },
                BorderBrush = ParseBrush("#DC2626", "#DC2626"),
                Foreground = ParseBrush("#FCA5A5", "#FCA5A5"),
                Content = "Delete",
                MinHeight = 28,
                Padding = new Thickness(10, 3),
                FontSize = 11
            };
            delBtn.Click += (_, _) =>
            {
                if (_project is null) return;
                (int delBlobs, long reclaimed) = ModWorkspaceService.DeleteSnapshot(_project, capSnap.Id);
                SetStatus($"Deleted '{capSnap.Name}' ({delBlobs} blob(s), reclaimed {ToolchainManagerService.FormatBytes(reclaimed)})");
                RefreshAll();
                ProjectChanged?.Invoke();
            };
            actions.Children.Add(delBtn);

            Grid.SetColumn(actions, 1);
            grid.Children.Add(actions);

            SnapshotsListPanel.Children.Add(new Border
            {
                Background = ParseBrush("#13151D", "#13151D"),
                BorderBrush = ParseBrush("#252834", "#252834"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 10),
                Child = grid
            });
        }
    }

    #region Event Handlers

    private void OnSubTabClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tab })
        {
            SelectSubTab(tab);
        }
    }

    private void OnLaunchModdedClicked(object? sender, RoutedEventArgs e)
    {
        if (_project is null) return;
        try
        {
            ModWorkspaceService.LaunchGame(_project, modded: true);
            SetStatus($"Launched Modded {_project.Title}");
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, isError: true);
        }
    }

    private void OnLogSnapshotClicked(object? sender, RoutedEventArgs e)
    {
        _modalMode = ActiveModalMode.LogSnapshot;
        ModalTitleText.Text = "Log Snapshot";
        ModalMessageText.Text = $"Save a deduplicated checkpoint of {_diff.TotalChangedCount} changed file(s) in '{_project?.Title}'.";
        ModalInputNameBox.IsVisible = true;
        ModalInputNoteBox.IsVisible = true;
        ModalInputNameBox.Text = $"Checkpoint {_storeStats.SnapshotCount + 1}";
        ModalInputNoteBox.Text = "";
        ModalConfirmBtn.Content = "Save Snapshot";
        ModalOverlay.IsVisible = true;
    }

    private void OnConsolidateSnapshotsClicked(object? sender, RoutedEventArgs e)
    {
        _modalMode = ActiveModalMode.Consolidate;
        ModalTitleText.Text = "Clear Old & Snapshot Now";
        ModalMessageText.Text = "This saves a fresh snapshot of your current Modded/ state, deletes all older snapshot manifests, and garbage-collects unreferenced blobs to reclaim disk space.";
        ModalInputNameBox.IsVisible = true;
        ModalInputNoteBox.IsVisible = true;
        ModalInputNameBox.Text = "Milestone Baseline";
        ModalInputNoteBox.Text = "";
        ModalConfirmBtn.Content = "Consolidate";
        ModalOverlay.IsVisible = true;
    }

    private void OpenRestoreConfirmModal(ModSnapshotManifest snap)
    {
        _modalMode = ActiveModalMode.RestoreSnapshot;
        _pendingRestoreSnapshotId = snap.Id;
        ModalTitleText.Text = $"Restore '{snap.Name}'?";
        ModalMessageText.Text = "Modded/ will be reverted to this snapshot's exact files (personal files in User Data/ are preserved untouched). Any unsaved changes since this snapshot will be overwritten.";
        ModalInputNameBox.IsVisible = false;
        ModalInputNoteBox.IsVisible = false;
        ModalConfirmBtn.Content = "Restore Snapshot";
        ModalOverlay.IsVisible = true;
    }

    private void OnDismissStalenessClicked(object? sender, RoutedEventArgs e)
    {
        if (_project is null) return;
        _project.StalenessDismissedUtc = DateTime.UtcNow.ToString("O");
        _project.StalenessDismissedFingerprint = ModWorkspaceService.BuildStalenessFingerprint(_diff);
        ModWorkspaceService.SaveModProject(_registry, _project);
        StalenessBannerBorder.IsVisible = false;
    }

    private void OnModalCancelClicked(object? sender, RoutedEventArgs e)
    {
        ModalOverlay.IsVisible = false;
        _modalMode = ActiveModalMode.None;
        _pendingRestoreSnapshotId = null;
    }

    private void OnModalConfirmClicked(object? sender, RoutedEventArgs e)
    {
        if (_project is null) return;
        try
        {
            switch (_modalMode)
            {
                case ActiveModalMode.LogSnapshot:
                    ModSnapshotManifest snap = ModWorkspaceService.CreateSnapshot(
                        _registry, _project, ModalInputNameBox.Text ?? "Snapshot", ModalInputNoteBox.Text);
                    SetStatus($"Logged snapshot '{snap.Name}' ({snap.FileCount} file(s)).");
                    break;
                case ActiveModalMode.Consolidate:
                    ModSnapshotConsolidateResult res = ModWorkspaceService.ConsolidateSnapshots(
                        _registry, _project, ModalInputNameBox.Text, ModalInputNoteBox.Text);
                    SetStatus(res.Message);
                    break;
                case ActiveModalMode.RestoreSnapshot when !string.IsNullOrWhiteSpace(_pendingRestoreSnapshotId):
                    ModWorkspaceService.RestoreSnapshot(_project, _pendingRestoreSnapshotId);
                    SetStatus("Restored snapshot cleanly.");
                    break;
            }
            ModalOverlay.IsVisible = false;
            _modalMode = ActiveModalMode.None;
            _pendingRestoreSnapshotId = null;
            RefreshAll();
            ProjectChanged?.Invoke();
        }
        catch (Exception ex)
        {
            ModalOverlay.IsVisible = false;
            SetStatus(ex.Message, isError: true);
        }
    }

    private void OnToggleEditorFavoriteClicked(object? sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_selectedEditorRelative))
        {
            ToggleFavorite(_selectedEditorRelative);
        }
    }

    private void OnRevealEditorFileClicked(object? sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_selectedEditorFileFull) && File.Exists(_selectedEditorFileFull))
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{_selectedEditorFileFull}\"",
                    UseShellExecute = true
                });
            }
            catch { }
        }
    }

    private void OnRevertEditorFileClicked(object? sender, RoutedEventArgs e)
    {
        EditorTextBox.Text = _loadedEditorText;
        SetStatus("Reverted unsaved editor changes.");
    }

    private void OnSaveEditorFileClicked(object? sender, RoutedEventArgs e)
    {
        if (_project is null || string.IsNullOrWhiteSpace(_selectedEditorFileFull)) return;
        try
        {
            string text = EditorTextBox.Text ?? "";
            ModWorkspaceService.WriteEditableTextFileSafe(_project, _selectedEditorFileFull, text);
            _loadedEditorText = text;
            SetStatus($"Saved {_selectedEditorRelative}");
            RefreshAll();
            ProjectChanged?.Invoke();
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, isError: true);
        }
    }

    private async void OnCopyExposeTunablesPromptClicked(object? sender, RoutedEventArgs e)
    {
        if (_project is null) return;
        try
        {
            TopLevel? top = TopLevel.GetTopLevel(this);
            if (top?.Clipboard is not null)
            {
                await top.Clipboard.SetTextAsync(FullRunPromptService.BuildExposeTunablesPrompt(_project));
                SetStatus("Copied 'Expose Tunables' prompt to clipboard.");
            }
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, isError: true);
        }
    }

    private void OnSaveTunablesClicked(object? sender, RoutedEventArgs e)
    {
        if (_project is null) return;
        try
        {
            int count = 0;
            var touchedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach ((ModTunableDef def, Func<string> getter) in _tunableEditors)
            {
                ModWorkspaceService.ApplyTunableValue(_project, def, getter());
                if (!string.IsNullOrWhiteSpace(def.File))
                {
                    touchedFiles.Add(def.File);
                }
                count++;
            }
            SetStatus($"Saved {count} tunable(s) to {Math.Max(1, touchedFiles.Count)} file(s).");
            RefreshAll();
            ProjectChanged?.Invoke();
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, isError: true);
        }
    }

    #endregion

    #region Helpers

    private string ResolveFavoriteOrModPath(string relPath)
    {
        if (_project is null) return relPath;
        if (relPath.StartsWith("workshop/", StringComparison.OrdinalIgnoreCase))
        {
            return Path.Combine(_project.WorkshopPath, relPath["workshop/".Length..].Replace('/', Path.DirectorySeparatorChar));
        }
        return Path.Combine(_project.ModdedPath, relPath.Replace('/', Path.DirectorySeparatorChar));
    }

    private static List<(string RelDisplay, string FullPath, long SizeBytes)> EnumerateWorkshopFiles(string workshopRoot)
    {
        var list = new List<(string, string, long)>();
        if (string.IsNullOrWhiteSpace(workshopRoot) || !Directory.Exists(workshopRoot)) return list;
        try
        {
            foreach (string file in Directory.EnumerateFiles(workshopRoot, "*.*", SearchOption.AllDirectories)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                string rel = Path.GetRelativePath(workshopRoot, file).Replace('\\', '/');
                if (rel.StartsWith(ModWorkspaceService.SnapshotsDirName + "/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                long len = 0;
                try { len = new FileInfo(file).Length; } catch { }
                list.Add(($"workshop/{rel}", file, len));
            }
        }
        catch { }
        return list;
    }

    private static TextBlock MakeMutedRow(string text) => new()
    {
        Text = text,
        FontSize = 11.5,
        Foreground = ParseBrush("#64748B", "#64748B"),
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(2, 2)
    };

    private void SetStatus(string message, bool isError = false)
    {
        ActionStatusText.Text = message;
        ActionStatusText.Foreground = ParseBrush(isError ? "#F87171" : "#34D399", "#34D399");
    }

    private void OpenInExplorer(string path) => OpenInExplorerStatic(path);

    private void RenderScopeTab()
    {
        if (_project is null) return;

        ModOverviewBox.Text = _project.ModOverview ?? "";

        List<BlueprintItem> allBlueprints = BlueprintService.ScanBlueprints(_registry.BlueprintsRoot);
        var linkedSet = new HashSet<string>(_project.BlueprintIds, StringComparer.OrdinalIgnoreCase);
        List<BlueprintItem> appliedBlueprints = allBlueprints
            .Where(bp => linkedSet.Contains(bp.Id))
            .ToList();

        ScopeBlueprintsListPanel.Children.Clear();
        if (appliedBlueprints.Count == 0)
        {
            ScopeBlueprintsListPanel.Children.Add(MakeMutedRow("No blueprints applied to this project yet."));
        }
        else
        {
            foreach (BlueprintItem bp in appliedBlueprints)
            {
                string bpId = bp.Id;
                bool isExpanded = _expandedBlueprintIds.Contains(bpId);

                var cardStack = new StackPanel { Spacing = 6 };
                var topRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };

                var chevronTb = new TextBlock
                {
                    Text = isExpanded ? "▾" : "▸",
                    FontSize = 12,
                    FontWeight = FontWeight.Bold,
                    Foreground = ParseBrush("#38BDF8", "#38BDF8"),
                    Width = 14,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(chevronTb, 0);
                topRow.Children.Add(chevronTb);

                var titleTb = new TextBlock
                {
                    Text = bp.Title,
                    FontSize = 12.5,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = ParseBrush("#ECFEFF", "#F8FAFC"),
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(titleTb, 1);
                topRow.Children.Add(titleTb);

                var pills = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                (string pBg, string pBorder, string pFg) = GetScopeConsoleBadgeColors(bp);
                pills.Children.Add(new Border
                {
                    Background = ParseBrush(pBg, "#475569"),
                    BorderBrush = ParseBrush(pBorder, "#64748B"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 1.5),
                    Child = new TextBlock
                    {
                        Text = bp.PlatformsLabel,
                        FontSize = 9.5,
                        FontWeight = FontWeight.Bold,
                        Foreground = ParseBrush(pFg, "#F8FAFC")
                    }
                });
                if (!string.IsNullOrWhiteSpace(bp.Genre))
                {
                    pills.Children.Add(new Border
                    {
                        Background = ParseBrush("#161924", "#161924"),
                        BorderBrush = ParseBrush("#272A35", "#272A35"),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(6, 1.5),
                        Child = new TextBlock
                        {
                            Text = bp.Genre,
                            FontSize = 9.5,
                            FontWeight = FontWeight.SemiBold,
                            Foreground = ParseBrush("#CBD5E1", "#CBD5E1")
                        }
                    });
                }
                Grid.SetColumn(pills, 2);
                topRow.Children.Add(pills);

                var headerBtn = new Button
                {
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Content = topRow
                };
                headerBtn.Click += (_, _) =>
                {
                    if (!_expandedBlueprintIds.Add(bpId))
                    {
                        _expandedBlueprintIds.Remove(bpId);
                    }
                    RenderScopeTab();
                };
                cardStack.Children.Add(headerBtn);

                if (isExpanded)
                {
                    List<string> details = bp.Checklist.Count > 0
                        ? bp.Checklist
                        : (!string.IsNullOrWhiteSpace(bp.Summary) ? [bp.Summary] : []);
                    if (details.Count > 0)
                    {
                        var checklistStack = new StackPanel { Spacing = 4, Margin = new Thickness(18, 4, 0, 0) };
                        foreach (string bulletItem in details)
                        {
                            string clean = bulletItem.Replace("**", "").Replace("`", "");
                            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
                            var dot = new TextBlock
                            {
                                Text = "•",
                                FontSize = 12,
                                FontWeight = FontWeight.Bold,
                                Foreground = ParseBrush("#38BDF8", "#38BDF8"),
                                Margin = new Thickness(0, 0, 7, 0)
                            };
                            Grid.SetColumn(dot, 0);
                            var txt = new TextBlock
                            {
                                Text = clean,
                                FontSize = 11,
                                LineHeight = 16,
                                Foreground = ParseBrush("#CBD5E1", "#CBD5E1"),
                                TextWrapping = TextWrapping.Wrap
                            };
                            Grid.SetColumn(txt, 1);
                            row.Children.Add(dot);
                            row.Children.Add(txt);
                            checklistStack.Children.Add(row);
                        }
                        cardStack.Children.Add(checklistStack);
                    }
                }

                ScopeBlueprintsListPanel.Children.Add(new Border
                {
                    Background = ParseBrush("#0B1E28", "#0B1E28"),
                    BorderBrush = ParseBrush(isExpanded ? "#06B6D4" : "#1E3A4A", "#1E3A4A"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(10, 8),
                    Child = cardStack
                });
            }
        }

        ScopeCustomNotesPanel.Children.Clear();
        List<SiloedModEntry> siloedMods = ModWorkspaceService.DiscoverSiloedMods(_project.ModdedPath);
        if (siloedMods.Count > 0)
        {
            foreach (SiloedModEntry sm in siloedMods)
            {
                string itemKey = $"silo:{sm.FolderName}";
                string capturedFolder = sm.FolderName;
                string capturedName = sm.Name;
                bool isExpanded = _expandedCustomKeys.Contains(itemKey);

                var cardStack = new StackPanel { Spacing = 6 };
                var outerTop = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };

                var check = new CheckBox
                {
                    IsChecked = sm.Enabled,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0)
                };
                check.IsCheckedChanged += (_, _) =>
                {
                    bool nextEnabled = check.IsChecked == true;
                    ModWorkspaceService.SetSiloedModEnabled(_project.ModdedPath, capturedFolder, nextEnabled);
                    SetStatus($"{(nextEnabled ? "Enabled" : "Disabled")} mods/{capturedFolder}/ (reload game to apply; quick save states do not transfer)");
                };
                Grid.SetColumn(check, 0);
                outerTop.Children.Add(check);

                var topRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto") };
                var chevronTb = new TextBlock
                {
                    Text = isExpanded ? "▾" : "▸",
                    FontSize = 12,
                    FontWeight = FontWeight.Bold,
                    Foreground = ParseBrush("#C084FC", "#C084FC"),
                    Width = 14,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(chevronTb, 0);
                topRow.Children.Add(chevronTb);

                var orderBadge = new Border
                {
                    Background = ParseBrush("#1E1B4B", "#1E1B4B"),
                    BorderBrush = ParseBrush("#4338CA", "#4338CA"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(5, 1),
                    Margin = new Thickness(0, 0, 7, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = $"#{sm.LoadOrder}",
                        FontSize = 9.5,
                        FontWeight = FontWeight.Bold,
                        Foreground = ParseBrush("#A5B4FC", "#A5B4FC")
                    }
                };
                Grid.SetColumn(orderBadge, 1);
                topRow.Children.Add(orderBadge);

                var titleStack = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 7,
                    VerticalAlignment = VerticalAlignment.Center
                };
                titleStack.Children.Add(new TextBlock
                {
                    Text = sm.Name,
                    FontSize = 12,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = ParseBrush("#F3E8FF", "#F3E8FF"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                });
                titleStack.Children.Add(new TextBlock
                {
                    Text = $"mods/{sm.FolderName}/",
                    FontSize = 10.5,
                    Foreground = ParseBrush("#94A3B8", "#94A3B8"),
                    VerticalAlignment = VerticalAlignment.Center
                });
                Grid.SetColumn(titleStack, 2);
                topRow.Children.Add(titleStack);

                if (!string.IsNullOrWhiteSpace(sm.Category))
                {
                    var badge = new Border
                    {
                        Background = ParseBrush("#161924", "#161924"),
                        BorderBrush = ParseBrush("#4C1D95", "#4C1D95"),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(6, 1.5),
                        Margin = new Thickness(8, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new TextBlock
                        {
                            Text = sm.Category,
                            FontSize = 9.5,
                            FontWeight = FontWeight.SemiBold,
                            Foreground = ParseBrush("#DDD6FE", "#DDD6FE")
                        }
                    };
                    Grid.SetColumn(badge, 3);
                    topRow.Children.Add(badge);
                }

                var headerBtn = new Button
                {
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Content = topRow
                };
                headerBtn.Click += (_, _) =>
                {
                    if (!_expandedCustomKeys.Add(itemKey))
                    {
                        _expandedCustomKeys.Remove(itemKey);
                    }
                    RenderScopeTab();
                };
                Grid.SetColumn(headerBtn, 1);
                outerTop.Children.Add(headerBtn);
                cardStack.Children.Add(outerTop);

                if (isExpanded)
                {
                    var details = new List<string>
                    {
                        $"Folder: mods/{sm.FolderName}/ (Load #{sm.LoadOrder}, A→Z — rename e.g. Z_{sm.FolderName} to load later)"
                    };
                    if (!string.IsNullOrWhiteSpace(sm.ModdedBehavior)) details.Add($"Modded: {sm.ModdedBehavior}");
                    if (!string.IsNullOrWhiteSpace(sm.VanillaBehavior)) details.Add($"Vanilla: {sm.VanillaBehavior}");
                    if (sm.Files.Count > 0) details.Add($"Files: {string.Join(", ", sm.Files)}");

                    var detailsStack = new StackPanel { Spacing = 4, Margin = new Thickness(26, 4, 0, 0) };
                    foreach (string detail in details)
                    {
                        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
                        var dot = new TextBlock
                        {
                            Text = "•",
                            FontSize = 12,
                            FontWeight = FontWeight.Bold,
                            Foreground = ParseBrush("#C084FC", "#C084FC"),
                            Margin = new Thickness(0, 0, 7, 0)
                        };
                        Grid.SetColumn(dot, 0);
                        var txt = new TextBlock
                        {
                            Text = detail,
                            FontSize = 11,
                            LineHeight = 16,
                            Foreground = ParseBrush("#CBD5E1", "#CBD5E1"),
                            TextWrapping = TextWrapping.Wrap
                        };
                        Grid.SetColumn(txt, 1);
                        row.Children.Add(dot);
                        row.Children.Add(txt);
                        detailsStack.Children.Add(row);
                    }
                    cardStack.Children.Add(detailsStack);
                }

                ScopeCustomNotesPanel.Children.Add(new Border
                {
                    Background = ParseBrush("#161124", "#161124"),
                    BorderBrush = ParseBrush(isExpanded ? "#7E22CE" : "#3B2860", "#3B2860"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(10, 8),
                    Child = cardStack
                });
            }
            return;
        }

        List<CustomChangeCardItem> customItems = LoadCustomChangeCards(_project);
        if (customItems.Count == 0)
        {
            ScopeCustomNotesPanel.Children.Add(MakeMutedRow("No custom changes listed yet."));
        }
        else
        {
            foreach (CustomChangeCardItem item in customItems)
            {
                string itemKey = item.Key;
                bool isExpanded = _expandedCustomKeys.Contains(itemKey);

                var cardStack = new StackPanel { Spacing = 6 };
                var topRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };

                var chevronTb = new TextBlock
                {
                    Text = isExpanded ? "▾" : "▸",
                    FontSize = 12,
                    FontWeight = FontWeight.Bold,
                    Foreground = ParseBrush("#C084FC", "#C084FC"),
                    Width = 14,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(chevronTb, 0);
                topRow.Children.Add(chevronTb);

                var titleTb = new TextBlock
                {
                    Text = item.Title,
                    FontSize = 12,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = ParseBrush("#F3E8FF", "#F3E8FF"),
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(titleTb, 1);
                topRow.Children.Add(titleTb);

                if (!string.IsNullOrWhiteSpace(item.Badge))
                {
                    var badge = new Border
                    {
                        Background = ParseBrush("#161924", "#161924"),
                        BorderBrush = ParseBrush("#4C1D95", "#4C1D95"),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(6, 1.5),
                        Margin = new Thickness(8, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new TextBlock
                        {
                            Text = item.Badge,
                            FontSize = 9.5,
                            FontWeight = FontWeight.SemiBold,
                            Foreground = ParseBrush("#DDD6FE", "#DDD6FE")
                        }
                    };
                    Grid.SetColumn(badge, 2);
                    topRow.Children.Add(badge);
                }

                var headerBtn = new Button
                {
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Content = topRow
                };
                headerBtn.Click += (_, _) =>
                {
                    if (!_expandedCustomKeys.Add(itemKey))
                    {
                        _expandedCustomKeys.Remove(itemKey);
                    }
                    RenderScopeTab();
                };
                cardStack.Children.Add(headerBtn);

                if (isExpanded && item.Details.Count > 0)
                {
                    var detailsStack = new StackPanel { Spacing = 4, Margin = new Thickness(18, 4, 0, 0) };
                    foreach (string detail in item.Details)
                    {
                        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
                        var dot = new TextBlock
                        {
                            Text = "•",
                            FontSize = 12,
                            FontWeight = FontWeight.Bold,
                            Foreground = ParseBrush("#C084FC", "#C084FC"),
                            Margin = new Thickness(0, 0, 7, 0)
                        };
                        Grid.SetColumn(dot, 0);
                        var txt = new TextBlock
                        {
                            Text = detail,
                            FontSize = 11,
                            LineHeight = 16,
                            Foreground = ParseBrush("#CBD5E1", "#CBD5E1"),
                            TextWrapping = TextWrapping.Wrap
                        };
                        Grid.SetColumn(txt, 1);
                        row.Children.Add(dot);
                        row.Children.Add(txt);
                        detailsStack.Children.Add(row);
                    }
                    cardStack.Children.Add(detailsStack);
                }

                ScopeCustomNotesPanel.Children.Add(new Border
                {
                    Background = ParseBrush("#161124", "#161124"),
                    BorderBrush = ParseBrush(isExpanded ? "#7E22CE" : "#3B2860", "#3B2860"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(10, 8),
                    Child = cardStack
                });
            }
        }
    }

    private sealed record CustomChangeCardItem(string Key, string Title, string? Badge, List<string> Details);

    private static List<CustomChangeCardItem> LoadCustomChangeCards(ModProjectEntry project)
    {
        var result = new List<CustomChangeCardItem>();
        var manifestIdsAndNames = new List<string>();

        string? manifestPath = null;
        if (!string.IsNullOrWhiteSpace(project.WorkshopPath))
        {
            string wsDir = Path.IsPathRooted(project.WorkshopPath)
                ? project.WorkshopPath
                : Path.GetFullPath(Path.Combine(project.ModdedPath, project.WorkshopPath));
            string cand = Path.Combine(wsDir, "mods_manifest.json");
            if (File.Exists(cand)) manifestPath = cand;
        }
        if (manifestPath is null && !string.IsNullOrWhiteSpace(project.ModdedPath))
        {
            string fallback = Path.Combine(project.ModdedPath, "port", "mods", "mods_manifest.json");
            if (File.Exists(fallback)) manifestPath = fallback;
        }

        if (!string.IsNullOrWhiteSpace(manifestPath))
        {
            try
            {
                JsonNode? root = JsonNode.Parse(File.ReadAllText(manifestPath));
                if (root?["mods"] is JsonArray modsArr)
                {
                    foreach (JsonNode? node in modsArr)
                    {
                        string? id = node?["id"]?.GetValue<string>();
                        string? name = node?["name"]?.GetValue<string>();
                        string title = !string.IsNullOrWhiteSpace(name) ? name! : (id ?? "");
                        if (string.IsNullOrWhiteSpace(title)) continue;

                        if (!string.IsNullOrWhiteSpace(id)) manifestIdsAndNames.Add(id!);
                        if (!string.IsNullOrWhiteSpace(name)) manifestIdsAndNames.Add(name!);

                        string? category = node?["category"]?.GetValue<string>();
                        var details = new List<string>();
                        string? modded = node?["modded_behavior"]?.GetValue<string>();
                        string? vanilla = node?["vanilla_behavior"]?.GetValue<string>();
                        string? applyMode = node?["apply_mode"]?.GetValue<string>();
                        if (!string.IsNullOrWhiteSpace(modded)) details.Add($"Modded: {modded}");
                        if (!string.IsNullOrWhiteSpace(vanilla)) details.Add($"Vanilla: {vanilla}");
                        if (!string.IsNullOrWhiteSpace(applyMode)) details.Add($"Apply mode: {applyMode}");
                        if (node?["files"] is JsonArray filesArr && filesArr.Count > 0)
                        {
                            var files = filesArr.Select(f => f?.GetValue<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
                            if (files.Count > 0) details.Add($"Files: {string.Join(", ", files)}");
                        }

                        result.Add(new CustomChangeCardItem(
                            !string.IsNullOrWhiteSpace(id) ? $"manifest:{id}" : $"manifest:{title}",
                            title,
                            category,
                            details));
                    }
                }
            }
            catch { }
        }

        foreach (string note in project.CustomScopeNotes)
        {
            if (string.IsNullOrWhiteSpace(note)) continue;
            if (manifestIdsAndNames.Any(tok => note.Contains(tok, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            string title = note.Trim();
            var details = new List<string>();
            int parenIdx = title.LastIndexOf(" (", StringComparison.Ordinal);
            if (parenIdx > 0 && title.EndsWith(")", StringComparison.Ordinal))
            {
                string inner = title[(parenIdx + 2)..^1].Trim();
                if (!string.IsNullOrWhiteSpace(inner))
                {
                    title = title[..parenIdx].Trim();
                    details.Add(inner);
                }
            }
            if (details.Count == 0)
            {
                details.Add(note.Trim());
            }

            result.Add(new CustomChangeCardItem($"note:{note.Trim()}", title, null, details));
        }

        return result;
    }

    private void OnSaveModOverviewClicked(object? sender, RoutedEventArgs e)
    {
        if (_project is null) return;
        _project.ModOverview = string.IsNullOrWhiteSpace(ModOverviewBox.Text) ? null : ModOverviewBox.Text.Trim();
        _project = ModWorkspaceService.SaveModProject(_registry, _project);
        SetStatus("Saved mod overview ✓");
        ProjectChanged?.Invoke();
    }

    private static (string BgHex, string BorderHex, string FgHex) GetScopeConsoleBadgeColors(BlueprintItem bp)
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
            PlatformIds.Pc  => ("#16A34A", "#22C55E", "#FFFFFF"),
            _               => ("#475569", "#64748B", "#F8FAFC")
        };
    }

    private static void OpenInExplorerStatic(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch { }
    }

    private static IBrush ParseBrush(string hex, string fallbackHex)
    {
        if (Color.TryParse(hex, out Color c)) return new SolidColorBrush(c);
        return new SolidColorBrush(Color.Parse(fallbackHex));
    }

    #endregion
}
