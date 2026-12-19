using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DecompObserver.Models;
using DecompObserver.Services;

namespace DecompObserver.Views;

public partial class SettingsWorkspaceView : UserControl
{
    private sealed class ActiveToolJob
    {
        public CancellationTokenSource Cts { get; } = new();
        public ToolchainProgress Progress { get; set; } = new(0, "Starting...", IsIndeterminate: true);
        public bool IsCancelling { get; set; }
        public DateTime LastUiUpdateUtc { get; set; } = DateTime.MinValue;
        public ProgressBar? ProgressBarControl { get; set; }
        public TextBlock? StatusTextControl { get; set; }
        public Button? CancelButtonControl { get; set; }
    }

    private readonly Dictionary<string, ActiveToolJob> _toolJobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _toolErrorNotes = new(StringComparer.OrdinalIgnoreCase);

    public const string ScopeAgents = "agents";
    public const string ScopeCustom = "custom";

    private ToolchainManagerService _toolchain = new();
    private WorkspaceRegistryService _workspaceRegistry = new();
    private string _hubRoot = "";
    private string _activeScopeId = "shared";
    private GameCanvasSnapshot? _activeSnapshot;
    private bool _bulkRunning;
    private bool _suppressPinCustomEvent;

    public event Action? ToolchainChanged;

    public string ActiveScopeId => _activeScopeId;
    public bool IsAgentsPanelVisible => AgentsPanel.IsVisible;
    public bool IsCustomPanelVisible => CustomPanel.IsVisible;
    public bool IsToolchainCardsPanelVisible => ToolchainCardsPanel.IsVisible;
    public int AgentDocsCardCount => AgentDocsListPanel.Children.Count;
    public int AgentPromptsCardCount => AgentPromptsListPanel.Children.Count;
    public int CustomToolCardCount => _workspaceRegistry.GetCustomToolchainItems().Count;
    public bool IsCustomPinnedFirst => _workspaceRegistry.GetPinCustomToolchainFirst();

    public IReadOnlyList<string> GetRenderedScopeTabLabels()
    {
        var labels = new List<string>();
        foreach (Control child in ToolchainScopeTabsPanel.Children)
        {
            if (child is not Button btn) continue;
            switch (btn.Content)
            {
                case TextBlock tb when !string.IsNullOrWhiteSpace(tb.Text):
                    labels.Add(tb.Text);
                    break;
                case StackPanel sp:
                    TextBlock? firstTb = sp.Children.OfType<TextBlock>().FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(firstTb?.Text))
                    {
                        labels.Add(firstTb.Text);
                    }
                    break;
            }
        }
        return labels;
    }

    public void SetPinCustomToolchainFirst(bool pinFirst)
    {
        _workspaceRegistry.SetPinCustomToolchainFirst(pinFirst);
        _suppressPinCustomEvent = true;
        try
        {
            PinCustomFirstCheckBox.IsChecked = pinFirst;
        }
        finally
        {
            _suppressPinCustomEvent = false;
        }
        RenderToolchainSection();
        ToolchainChanged?.Invoke();
    }

    public SettingsWorkspaceView()
    {
        InitializeComponent();
    }

    public void Bind(
        string hubRoot,
        WorkspaceRegistryService? workspaceRegistry = null,
        ToolchainManagerService? toolchain = null,
        bool renderNow = true)
    {
        _hubRoot = hubRoot;
        _workspaceRegistry = workspaceRegistry ?? new WorkspaceRegistryService();
        _toolchain = toolchain ?? new ToolchainManagerService();
        if (renderNow)
        {
            RenderToolchainSection();
        }
    }

    public void SetActiveGameSnapshot(GameCanvasSnapshot? snapshot)
    {
        _activeSnapshot = snapshot;
        if (AgentsPanel.IsVisible)
        {
            RenderAgentsPanel();
        }
    }

    public void RefreshToolchainStatus()
    {
        RenderToolchainSection();
    }

    public void SelectScope(string scopeId)
    {
        if (string.Equals(scopeId, ScopeAgents, StringComparison.OrdinalIgnoreCase))
        {
            _activeScopeId = ScopeAgents;
            RenderToolchainSection();
            return;
        }

        if (string.Equals(scopeId, ScopeCustom, StringComparison.OrdinalIgnoreCase))
        {
            _activeScopeId = ScopeCustom;
            RenderToolchainSection();
            return;
        }

        if (_toolchain.Scopes.Any(s => string.Equals(s.Id, scopeId, StringComparison.OrdinalIgnoreCase)))
        {
            _activeScopeId = scopeId.ToLowerInvariant();
            RenderToolchainSection();
        }
    }

    public void UpdateSyncStatus(string syncStatusText)
    {
        if (!string.IsNullOrWhiteSpace(syncStatusText))
        {
            SettingsSyncStatusText.Text = syncStatusText;
        }
    }

    private void OnOpenToolchainRootClicked(object? sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_toolchain.ToolchainRoot);
        OpenFolderInExplorer(_toolchain.ToolchainRoot);
    }

    private async void OnDownloadScopeAllClicked(object? sender, RoutedEventArgs e)
    {
        ToolchainScopeInfo scopeInfo = _toolchain.Scopes.FirstOrDefault(s =>
            string.Equals(s.Id, _activeScopeId, StringComparison.OrdinalIgnoreCase)) ?? _toolchain.Scopes[0];

        if (_bulkRunning)
        {
            ShowInfoModal("Downloads In Progress", "A bulk toolchain operation is already running. Watch each card for live progress.");
            return;
        }

        IReadOnlyList<ToolchainToolDef> scopeTools = _toolchain.GetToolsForScope(scopeInfo.Id);
        var autoTools = scopeTools
            .Where(t => t.InstallKind is ToolchainInstallKind.GitHubRelease
                or ToolchainInstallKind.DirectUrl
                or ToolchainInstallKind.PipPackageGroup)
            .Select(t => (Tool: t, Scan: _toolchain.InspectTool(t, _hubRoot)))
            .ToList();

        var missingAuto = autoTools
            .Where(x => !x.Tool.IsOptional && x.Scan.Status == ToolchainStatus.NotInstalled)
            .Select(x => x.Tool)
            .ToList();
        var updatableAuto = autoTools
            .Where(x => _toolchain.HasCachedUpdateAvailable(x.Tool, x.Scan))
            .Select(x => x.Tool)
            .ToList();

        var toProcess = missingAuto.Concat(updatableAuto).ToList();
        if (toProcess.Count == 0)
        {
            ShowInfoModal("Up to Date", $"All required {scopeInfo.Label} tools are already installed and up to date.");
            return;
        }

        await RunBulkInstallAsync(toProcess, isUpdate: missingAuto.Count == 0);
    }

    private async void OnCheckLatestClicked(object? sender, RoutedEventArgs e)
    {
        if (_bulkRunning)
        {
            ShowInfoModal("Downloads In Progress", "Wait for active downloads to finish before checking for updates.");
            return;
        }

        using var cts = new CancellationTokenSource();
        var progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = 5,
            IsIndeterminate = true,
            Height = 6,
            CornerRadius = new CornerRadius(3),
            Background = ParseBrush("#1A1E2B", "#1A1E2B"),
            Foreground = ParseBrush("#38BDF8", "#38BDF8")
        };
        var statusText = new TextBlock
        {
            Text = "Contacting upstream releases...",
            FontSize = 11.5,
            Foreground = ParseBrush("#38BDF8", "#38BDF8"),
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        ModalDialogBorder.MaxWidth = 560;
        ModalTitleText.Text = "Checking for Latest Versions";
        ModalMessageText.Text = "Querying upstream GitHub releases and runtime APIs across all toolchain scopes...";
        ModalBodyPanel.Children.Clear();
        ModalBodyPanel.Children.Add(progressBar);
        ModalBodyPanel.Children.Add(statusText);
        ModalBodyScroll.MaxHeight = 260;
        ModalBodyScroll.IsVisible = true;
        ModalButtonsPanel.Children.Clear();

        var cancelBtn = new Button { Classes = { "secondaryPillBtn" }, Content = "Cancel" };
        cancelBtn.Click += (_, _) =>
        {
            cancelBtn.IsEnabled = false;
            cancelBtn.Content = "Cancelling...";
            try { cts.Cancel(); } catch { }
        };
        ModalButtonsPanel.Children.Add(cancelBtn);
        ModalOverlay.IsVisible = true;

        var progress = new Progress<ToolchainProgress>(p =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                progressBar.IsIndeterminate = p.IsIndeterminate;
                progressBar.Value = Math.Clamp(p.Percent, 0, 100);
                statusText.Text = p.Message;
            });
        });

        ToolchainCheckResult result;
        try
        {
            result = await _toolchain.CheckForLatestVersionsAsync(_hubRoot, progress, cts.Token);
        }
        catch (OperationCanceledException)
        {
            CloseModal();
            return;
        }
        catch (Exception ex)
        {
            CloseModal();
            ShowInfoModal("Version Check Failed", ex.Message);
            return;
        }

        CloseModal();
        RenderToolchainSection();

        if (result.Updates.Count == 0)
        {
            string msg = result.ErrorCount == 0
                ? $"Checked {result.CheckedCount} upstream tool(s). Everything installed in Kiln's toolchain is already up to date."
                : $"Checked {result.CheckedCount} upstream tool(s) ({result.ErrorCount} failed: {result.LastError}). No updates found for installed tools.";
            ShowInfoModal("Up to Date", msg);
            return;
        }

        ShowUpdateConfirmModal(result.Updates);
    }

    private void RenderToolchainSection()
    {
        RenderScopeTabs();

        if (string.Equals(_activeScopeId, ScopeAgents, StringComparison.OrdinalIgnoreCase))
        {
            ToolchainScopeActionsGrid.IsVisible = false;
            ToolchainCardsPanel.IsVisible = false;
            ToolchainCardsPanel.Children.Clear();
            CustomPanel.IsVisible = false;
            AgentsPanel.IsVisible = true;

            RenderAgentsPanel();
            return;
        }

        if (string.Equals(_activeScopeId, ScopeCustom, StringComparison.OrdinalIgnoreCase))
        {
            ToolchainScopeActionsGrid.IsVisible = false;
            ToolchainCardsPanel.IsVisible = false;
            ToolchainCardsPanel.Children.Clear();
            AgentsPanel.IsVisible = false;
            CustomPanel.IsVisible = true;

            RenderCustomPanel();
            return;
        }

        AgentsPanel.IsVisible = false;
        CustomPanel.IsVisible = false;
        ToolchainScopeActionsGrid.IsVisible = true;
        ToolchainCardsPanel.IsVisible = true;

        ToolchainScopeInfo scopeInfo = _toolchain.Scopes.FirstOrDefault(s =>
            string.Equals(s.Id, _activeScopeId, StringComparison.OrdinalIgnoreCase)) ?? _toolchain.Scopes[0];

        IReadOnlyList<ToolchainToolDef> tools = _toolchain.GetToolsForScope(scopeInfo.Id);
        var inspected = tools
            .Select(t => (Tool: t, Scan: _toolchain.InspectTool(t, _hubRoot)))
            .ToList();

        long requiredEstBytes = tools.Where(t => !t.IsOptional).Sum(t => t.EstimatedInstalledBytes);
        long optionalEstBytes = tools.Where(t => t.IsOptional).Sum(t => t.EstimatedInstalledBytes);
        long installedBytes = _toolchain.GetScopeDiskUsageBytes(scopeInfo.Id);
        string installedSuffix = installedBytes > 0 ? $" · {ToolchainManagerService.FormatBytes(installedBytes)} installed" : "";
        if (requiredEstBytes == 0)
        {
            ToolchainScopeSpaceText.Text = optionalEstBytes > 0
                ? $"Optional per-game utilities (~{ToolchainManagerService.FormatBytes(optionalEstBytes)} total){installedSuffix}"
                : $"Optional per-game utilities{installedSuffix}";
        }
        else
        {
            string reqPart = $"~{ToolchainManagerService.FormatBytes(requiredEstBytes)} required";
            string optPart = optionalEstBytes > 0 ? $" (+~{ToolchainManagerService.FormatBytes(optionalEstBytes)} optional)" : "";
            ToolchainScopeSpaceText.Text = string.Equals(scopeInfo.Id, "shared", StringComparison.OrdinalIgnoreCase)
                ? $"Required for every platform · Estimated space: {reqPart}{optPart}{installedSuffix}"
                : $"{scopeInfo.Label} estimated space: {reqPart}{optPart}{installedSuffix}";
        }

        int missingAutoCount = inspected.Count(x =>
            !x.Tool.IsOptional
            && x.Tool.InstallKind is ToolchainInstallKind.GitHubRelease or ToolchainInstallKind.DirectUrl or ToolchainInstallKind.PipPackageGroup
            && x.Scan.Status == ToolchainStatus.NotInstalled);
        int updatableAutoCount = inspected.Count(x =>
            x.Tool.InstallKind is ToolchainInstallKind.GitHubRelease or ToolchainInstallKind.DirectUrl or ToolchainInstallKind.PipPackageGroup
            && _toolchain.HasCachedUpdateAvailable(x.Tool, x.Scan));
        DownloadScopeAllBtn.IsVisible = missingAutoCount > 0 || updatableAutoCount > 0;
        DownloadScopeAllBtn.Content = (missingAutoCount == 0 && updatableAutoCount > 0)
            ? $"Update {scopeInfo.Label} ({updatableAutoCount})"
            : (missingAutoCount > 0 && updatableAutoCount > 0)
                ? $"Install & Update {scopeInfo.Label}"
                : $"Download All {scopeInfo.Label}";

        var requiredNotInstalled = inspected
            .Where(x => !x.Tool.IsOptional && x.Scan.Status == ToolchainStatus.NotInstalled)
            .ToList();
        var requiredInstalled = inspected
            .Where(x => !x.Tool.IsOptional && x.Scan.Status != ToolchainStatus.NotInstalled)
            .ToList();
        var optionalTools = inspected
            .Where(x => x.Tool.IsOptional)
            .ToList();

        ToolchainCardsPanel.Children.Clear();
        bool hasRenderedAbove = false;
        if (requiredNotInstalled.Count > 0)
        {
            ToolchainCardsPanel.Children.Add(MakeSectionHeader("NOT INSTALLED", requiredNotInstalled.Count, "#F59E0B"));
            foreach ((ToolchainToolDef tool, ToolchainScanResult scan) in requiredNotInstalled)
            {
                ToolchainCardsPanel.Children.Add(BuildToolCard(tool, scan));
            }
            hasRenderedAbove = true;
        }

        if (requiredInstalled.Count > 0)
        {
            if (hasRenderedAbove)
            {
                ToolchainCardsPanel.Children.Add(new Border
                {
                    Height = 1,
                    Background = ParseBrush("#222634", "#222634"),
                    Margin = new Thickness(0, 6, 0, 4)
                });
            }
            ToolchainCardsPanel.Children.Add(MakeSectionHeader("INSTALLED", requiredInstalled.Count, "#34D399"));
            foreach ((ToolchainToolDef tool, ToolchainScanResult scan) in requiredInstalled)
            {
                ToolchainCardsPanel.Children.Add(BuildToolCard(tool, scan));
            }
            hasRenderedAbove = true;
        }

        if (optionalTools.Count > 0)
        {
            if (hasRenderedAbove)
            {
                ToolchainCardsPanel.Children.Add(new Border
                {
                    Height = 1,
                    Background = ParseBrush("#222634", "#222634"),
                    Margin = new Thickness(0, 6, 0, 4)
                });
            }
            ToolchainCardsPanel.Children.Add(MakeSectionHeader("OPTIONAL", optionalTools.Count, "#A78BFA"));
            foreach ((ToolchainToolDef tool, ToolchainScanResult scan) in optionalTools)
            {
                ToolchainCardsPanel.Children.Add(BuildToolCard(tool, scan));
            }
        }
    }

    private void RenderScopeTabs()
    {
        ToolchainScopeTabsPanel.Children.Clear();
        bool pinCustomFirst = _workspaceRegistry.GetPinCustomToolchainFirst();

        if (pinCustomFirst)
        {
            ToolchainScopeTabsPanel.Children.Add(BuildCustomTabButton());
        }

        foreach (ToolchainScopeInfo scope in _toolchain.Scopes)
        {
            bool active = string.Equals(scope.Id, _activeScopeId, StringComparison.OrdinalIgnoreCase);
            int notInstalled = _toolchain.GetMissingRequiredCount(scope.Id, _hubRoot);
            IBrush accent = ParseBrush(scope.AccentHex, "#3B82F6");

            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center
            };
            row.Children.Add(new TextBlock
            {
                Text = scope.Label,
                FontSize = 11.5,
                FontWeight = FontWeight.Bold,
                Foreground = active ? ParseBrush("#FFFFFF", "#FFFFFF") : ParseBrush("#CBD5E1", "#CBD5E1"),
                VerticalAlignment = VerticalAlignment.Center
            });
            if (notInstalled > 0)
            {
                row.Children.Add(new Border
                {
                    Background = ParseBrush("#2A1F0D", "#2A1F0D"),
                    BorderBrush = ParseBrush("#B45309", "#B45309"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(9),
                    Padding = new Thickness(6, 1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = notInstalled.ToString(),
                        FontSize = 10,
                        FontWeight = FontWeight.Bold,
                        Foreground = ParseBrush("#FCD34D", "#FCD34D"),
                        VerticalAlignment = VerticalAlignment.Center
                    }
                });
            }

            var btn = new Button
            {
                Classes = { "platformTabBtn" },
                Background = active ? ParseBrush("#1E2230", "#1E2230") : ParseBrush("#0D0F14", "#0D0F14"),
                BorderBrush = active ? accent : ParseBrush("#222634", "#222634"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 6),
                Content = row
            };
            string capturedScope = scope.Id;
            btn.Click += (_, _) => SelectScope(capturedScope);
            ToolchainScopeTabsPanel.Children.Add(btn);
        }

        bool agentsActive = string.Equals(_activeScopeId, ScopeAgents, StringComparison.OrdinalIgnoreCase);
        var agentsTabBtn = new Button
        {
            Classes = { "platformTabBtn" },
            Background = agentsActive ? ParseBrush("#1E2230", "#1E2230") : ParseBrush("#0D0F14", "#0D0F14"),
            BorderBrush = agentsActive ? ParseBrush("#10B981", "#10B981") : ParseBrush("#222634", "#222634"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 6),
            Content = new TextBlock
            {
                Text = "Agents",
                FontSize = 11.5,
                FontWeight = FontWeight.Bold,
                Foreground = agentsActive ? ParseBrush("#FFFFFF", "#FFFFFF") : ParseBrush("#CBD5E1", "#CBD5E1"),
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        agentsTabBtn.Click += (_, _) => SelectScope(ScopeAgents);
        ToolchainScopeTabsPanel.Children.Add(agentsTabBtn);

        if (!pinCustomFirst)
        {
            ToolchainScopeTabsPanel.Children.Add(BuildCustomTabButton());
        }
    }

    private Button BuildCustomTabButton()
    {
        bool customActive = string.Equals(_activeScopeId, ScopeCustom, StringComparison.OrdinalIgnoreCase);
        int customCount = _workspaceRegistry.GetCustomToolchainItems().Count;

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(new TextBlock
        {
            Text = "Custom",
            FontSize = 11.5,
            FontWeight = FontWeight.Bold,
            Foreground = customActive ? ParseBrush("#FFFFFF", "#FFFFFF") : ParseBrush("#CBD5E1", "#CBD5E1"),
            VerticalAlignment = VerticalAlignment.Center
        });
        if (customCount > 0)
        {
            row.Children.Add(new Border
            {
                Background = ParseBrush("#0E2433", "#0E2433"),
                BorderBrush = ParseBrush("#0891B2", "#0891B2"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(6, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = customCount.ToString(),
                    FontSize = 10,
                    FontWeight = FontWeight.Bold,
                    Foreground = ParseBrush("#67E8F9", "#67E8F9"),
                    VerticalAlignment = VerticalAlignment.Center
                }
            });
        }

        var btn = new Button
        {
            Classes = { "platformTabBtn" },
            Background = customActive ? ParseBrush("#1E2230", "#1E2230") : ParseBrush("#0D0F14", "#0D0F14"),
            BorderBrush = customActive ? ParseBrush("#06B6D4", "#06B6D4") : ParseBrush("#222634", "#222634"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 6),
            Content = row
        };
        btn.Click += (_, _) => SelectScope(ScopeCustom);
        return btn;
    }

    private Border BuildToolCard(ToolchainToolDef tool, ToolchainScanResult scan)
    {
        bool hasActiveJob = _toolJobs.TryGetValue(tool.Id, out ActiveToolJob? activeJob);
        bool hasErrNote = _toolErrorNotes.TryGetValue(tool.Id, out string? errNote);

        var leftCol = new StackPanel
        {
            Spacing = 4,
            Margin = new Thickness(0, 0, 14, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        var titleRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleRow.Children.Add(new TextBlock
        {
            Text = tool.Name,
            FontSize = 13.5,
            FontWeight = FontWeight.Bold,
            Foreground = ParseBrush("#F8FAFC", "#F8FAFC"),
            VerticalAlignment = VerticalAlignment.Center
        });
        if (scan.Status == ToolchainStatus.DetectedExternal)
        {
            titleRow.Children.Add(MakeChip("External", "#0F223A", "#0284C7", "#7DD3FC"));
        }
        leftCol.Children.Add(titleRow);

        var descBlock = new TextBlock
        {
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap
        };
        descBlock.Inlines!.Add(new Run(tool.Description)
        {
            Foreground = ParseBrush("#94A3B8", "#94A3B8")
        });

        ToolchainLatestInfo? cachedLatest = _toolchain.TryGetCachedLatestInfo(tool.Id);
        bool hasUpdate = _toolchain.HasCachedUpdateAvailable(tool, scan);
        if (hasUpdate && cachedLatest is not null)
        {
            string oldVer = string.IsNullOrWhiteSpace(scan.VersionLabel) ? "unknown" : scan.VersionLabel;
            descBlock.Inlines.Add(new Run($"  ·  Update available: {oldVer} → {cachedLatest.LatestVersion}")
            {
                Foreground = ParseBrush("#38BDF8", "#38BDF8"),
                FontWeight = FontWeight.SemiBold
            });
        }
        else if (scan.Status == ToolchainStatus.Installed && !string.IsNullOrWhiteSpace(scan.VersionLabel))
        {
            descBlock.Inlines.Add(new Run($"  ·  Installed ({scan.VersionLabel})")
            {
                Foreground = ParseBrush("#64748B", "#64748B")
            });
        }
        else if (scan.Status == ToolchainStatus.NotInstalled && cachedLatest is not null && !string.IsNullOrWhiteSpace(cachedLatest.LatestVersion))
        {
            descBlock.Inlines.Add(new Run($"  ·  Latest: {cachedLatest.LatestVersion}")
            {
                Foreground = ParseBrush("#64748B", "#64748B")
            });
        }
        else if (scan.Status == ToolchainStatus.DetectedExternal && !string.IsNullOrWhiteSpace(scan.ResolvedPath))
        {
            descBlock.Inlines.Add(new Run($"  ·  Linked: {scan.ResolvedPath}")
            {
                Foreground = ParseBrush("#38BDF8", "#38BDF8")
            });
        }
        leftCol.Children.Add(descBlock);

        // Inline loading bar & status text
        AppendProgressOrError(leftCol, activeJob, hasErrNote, errNote);

        // Right-column actions
        Control rightActions = BuildToolActionControls(tool, scan, activeJob);

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto")
        };
        Grid.SetColumn(leftCol, 0);
        Grid.SetColumn(rightActions, 1);
        grid.Children.Add(leftCol);
        grid.Children.Add(rightActions);

        var card = new Border
        {
            Background = ParseBrush("#0D0F14", "#0D0F14"),
            BorderBrush = ParseBrush("#1E2230", "#1E2230"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 11),
            Child = grid
        };
        if (!string.IsNullOrWhiteSpace(scan.ResolvedPath))
        {
            ToolTip.SetTip(card, scan.ResolvedPath);
        }

        return card;
    }

    private Control BuildToolActionControls(ToolchainToolDef tool, ToolchainScanResult scan, ActiveToolJob? activeJob)
    {
        bool isRunning = activeJob is not null;
        if (tool.InstallKind == ToolchainInstallKind.Bundled)
        {
            return new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { MakeChip("Built-in", "#0B2018", "#059669", "#6EE7B7") }
            };
        }

        var actionRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };

        if (isRunning && activeJob is not null)
        {
            Button cancelBtn = MakeCompactButton(activeJob.IsCancelling ? "Cancelling..." : "Cancel", isPrimary: false, isDanger: true);
            cancelBtn.IsEnabled = !activeJob.IsCancelling;
            cancelBtn.Click += (_, _) => CancelToolJob(tool.Id);
            activeJob.CancelButtonControl = cancelBtn;
            actionRow.Children.Add(cancelBtn);
            return actionRow;
        }

        if (scan.Status == ToolchainStatus.Installed)
        {
            bool hasUpdate = _toolchain.HasCachedUpdateAvailable(tool, scan);
            Button reinstallBtn = MakeCompactButton(hasUpdate ? "Update" : "Reinstall", isPrimary: hasUpdate);
            reinstallBtn.Click += async (_, _) => await RunToolInstallJobAsync(
                tool,
                (prog, ct) => _toolchain.DownloadAndInstallAsync(tool, _hubRoot, prog, ct));
            actionRow.Children.Add(reinstallBtn);

            Button removeBtn = MakeCompactButton("Remove", isPrimary: false, isDanger: true);
            removeBtn.Click += (_, _) =>
            {
                try
                {
                    _toolchain.RemoveInstalledTool(tool);
                    _toolErrorNotes.Remove(tool.Id);
                    RenderToolchainSection();
                    ToolchainChanged?.Invoke();
                }
                catch (Exception ex)
                {
                    _toolErrorNotes[tool.Id] = ex.Message;
                    RenderToolchainSection();
                }
            };
            actionRow.Children.Add(removeBtn);
        }
        else if (scan.Status == ToolchainStatus.DetectedExternal)
        {
            Button changeLinkBtn = MakeCompactButton("Change Link", isPrimary: false);
            changeLinkBtn.Click += (_, _) => ShowLinkToolModal(tool, scan.ResolvedPath);
            actionRow.Children.Add(changeLinkBtn);

            Button unlinkBtn = MakeCompactButton("Unlink", isPrimary: false, isDanger: true);
            unlinkBtn.Click += (_, _) =>
            {
                _toolchain.UnlinkExternalTool(tool);
                _toolErrorNotes.Remove(tool.Id);
                RenderToolchainSection();
                ToolchainChanged?.Invoke();
            };
            actionRow.Children.Add(unlinkBtn);

            if (tool.InstallKind != ToolchainInstallKind.VisitAndImport)
            {
                Button dlBtn = MakeCompactButton("Download", isPrimary: false);
                dlBtn.Click += async (_, _) => await RunToolInstallJobAsync(
                    tool,
                    (prog, ct) => _toolchain.DownloadAndInstallAsync(tool, _hubRoot, prog, ct));
                actionRow.Children.Add(dlBtn);
            }
        }
        else if (tool.InstallKind == ToolchainInstallKind.VisitAndImport)
        {
            if (!string.IsNullOrWhiteSpace(tool.WebsiteUrl))
            {
                Button siteBtn = MakeCompactButton("Website", isPrimary: false);
                string url = tool.WebsiteUrl;
                siteBtn.Click += (_, _) =>
                {
                    try { Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true }); } catch { }
                };
                actionRow.Children.Add(siteBtn);
            }

            Button linkBtn = MakeCompactButton("Link Existing", isPrimary: true);
            linkBtn.Click += (_, _) => ShowLinkToolModal(tool, null);
            actionRow.Children.Add(linkBtn);
        }
        else
        {
            Button dlBtn = MakeCompactButton("Download", isPrimary: true);
            dlBtn.Click += async (_, _) => await RunToolInstallJobAsync(
                tool,
                (prog, ct) => _toolchain.DownloadAndInstallAsync(tool, _hubRoot, prog, ct));
            actionRow.Children.Add(dlBtn);
        }

        return actionRow;
    }

    private async Task RunBulkInstallAsync(IReadOnlyList<ToolchainToolDef> queue, bool isUpdate)
    {
        if (_bulkRunning || queue.Count == 0) return;
        List<ToolchainToolDef> sortedQueue = ToolchainManagerService.SortToolsForInstall(queue);
        if (sortedQueue.Count == 0) return;

        _bulkRunning = true;
        DownloadScopeAllBtn.IsEnabled = false;
        CheckLatestBtn.IsEnabled = false;

        var preQueuedJobs = new Dictionary<string, ActiveToolJob>(StringComparer.OrdinalIgnoreCase);
        foreach (ToolchainToolDef tool in sortedQueue)
        {
            if (_toolJobs.ContainsKey(tool.Id)) continue;
            var job = new ActiveToolJob
            {
                Progress = new ToolchainProgress(0, isUpdate ? "Queued for update..." : "Queued...", IsIndeterminate: true)
            };
            _toolJobs[tool.Id] = job;
            _toolErrorNotes.Remove(tool.Id);
            preQueuedJobs[tool.Id] = job;
        }

        if (!sortedQueue.Any(t => string.Equals(t.Scope, _activeScopeId, StringComparison.OrdinalIgnoreCase)))
        {
            _activeScopeId = sortedQueue[0].Scope;
        }
        RenderToolchainSection();

        int succeeded = 0;
        int cancelled = 0;
        int failed = 0;

        try
        {
            foreach (ToolchainToolDef tool in sortedQueue)
            {
                if (!preQueuedJobs.TryGetValue(tool.Id, out ActiveToolJob? job))
                {
                    continue;
                }

                if (job.IsCancelling || job.Cts.IsCancellationRequested)
                {
                    _toolJobs.Remove(tool.Id);
                    _toolErrorNotes[tool.Id] = "Cancelled.";
                    job.Cts.Dispose();
                    cancelled++;
                    RenderToolchainSection();
                    continue;
                }

                (bool ok, bool wasCancelled) = await ExecuteToolJobAsync(
                    tool,
                    job,
                    (prog, ct) => _toolchain.DownloadAndInstallAsync(tool, _hubRoot, prog, ct));
                if (ok) succeeded++;
                else if (wasCancelled) cancelled++;
                else failed++;
            }
        }
        finally
        {
            _bulkRunning = false;
            DownloadScopeAllBtn.IsEnabled = true;
            CheckLatestBtn.IsEnabled = true;
            RenderToolchainSection();
        }

        string noun = isUpdate ? "updated" : "installed";
        string summary = failed == 0 && cancelled == 0
            ? $"Successfully {noun} {succeeded} tool(s)."
            : $"Completed: {succeeded} {noun}, {cancelled} cancelled, {failed} failed (check individual cards for details).";
        ShowInfoModal("Downloads Finished!", summary);
    }

    private Task<bool> RunToolInstallJobAsync(
        ToolchainToolDef tool,
        Func<IProgress<ToolchainProgress>, CancellationToken, Task<ToolchainScanResult>> work)
    {
        if (_toolJobs.ContainsKey(tool.Id)) return Task.FromResult(false);

        var job = new ActiveToolJob();
        _toolJobs[tool.Id] = job;
        _toolErrorNotes.Remove(tool.Id);
        RenderToolchainSection();

        return RunWrappedJobAsync(tool, job, work);
    }

    private async Task<bool> RunWrappedJobAsync(
        ToolchainToolDef tool,
        ActiveToolJob job,
        Func<IProgress<ToolchainProgress>, CancellationToken, Task<ToolchainScanResult>> work)
    {
        (bool ok, _) = await ExecuteToolJobAsync(tool, job, work);
        return ok;
    }

    private async Task<(bool Succeeded, bool Cancelled)> ExecuteToolJobAsync(
        ToolchainToolDef tool,
        ActiveToolJob job,
        Func<IProgress<ToolchainProgress>, CancellationToken, Task<ToolchainScanResult>> work)
    {
        var progress = new Progress<ToolchainProgress>(p =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_toolJobs.TryGetValue(tool.Id, out ActiveToolJob? current))
                {
                    return;
                }

                bool modeChanged = current.Progress.IsIndeterminate != p.IsIndeterminate;
                current.Progress = p;

                DateTime now = DateTime.UtcNow;
                if (!modeChanged && p.Percent < 99.5 && (now - current.LastUiUpdateUtc).TotalMilliseconds < 50)
                {
                    return;
                }
                current.LastUiUpdateUtc = now;

                if (current.ProgressBarControl is not null)
                {
                    current.ProgressBarControl.IsIndeterminate = p.IsIndeterminate;
                    current.ProgressBarControl.Value = Math.Clamp(p.Percent, 0, 100);
                }
                if (current.StatusTextControl is not null && !current.IsCancelling)
                {
                    current.StatusTextControl.Text = p.Message;
                }
            });
        });

        try
        {
            await work(progress, job.Cts.Token);
            _toolJobs.Remove(tool.Id);
            RenderToolchainSection();
            ToolchainChanged?.Invoke();
            return (true, false);
        }
        catch (OperationCanceledException)
        {
            _toolJobs.Remove(tool.Id);
            _toolErrorNotes[tool.Id] = "Cancelled.";
            RenderToolchainSection();
            return (false, true);
        }
        catch (Exception ex)
        {
            _toolJobs.Remove(tool.Id);
            _toolErrorNotes[tool.Id] = ex.Message;
            RenderToolchainSection();
            return (false, false);
        }
        finally
        {
            job.Cts.Dispose();
        }
    }

    private void ShowUpdateConfirmModal(IReadOnlyList<ToolchainUpdateCandidate> updates)
    {
        ModalDialogBorder.MaxWidth = 560;
        ModalBodyScroll.MaxHeight = 260;
        long totalEst = updates.Sum(u => u.EstimatedBytes);
        ModalTitleText.Text = "Updates Available";
        ModalMessageText.Text =
            $"Newer upstream releases were found for {updates.Count} installed tool(s). " +
            $"Updating will replace those existing copies in toolchain/ (~{ToolchainManagerService.FormatBytes(totalEst)} on disk). " +
            "Do you want to update them now?";

        ModalBodyPanel.Children.Clear();
        foreach (ToolchainUpdateCandidate upd in updates)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            var nameTb = new TextBlock
            {
                Text = upd.Tool.Name,
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = ParseBrush("#F8FAFC", "#F8FAFC"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            };
            var verRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center
            };
            verRow.Children.Add(new TextBlock
            {
                Text = upd.CurrentVersion,
                FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
                FontSize = 11,
                Foreground = ParseBrush("#94A3B8", "#94A3B8"),
                VerticalAlignment = VerticalAlignment.Center
            });
            verRow.Children.Add(new TextBlock
            {
                Text = "→",
                FontSize = 11,
                Foreground = ParseBrush("#64748B", "#64748B"),
                VerticalAlignment = VerticalAlignment.Center
            });
            verRow.Children.Add(new TextBlock
            {
                Text = upd.LatestVersion,
                FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
                FontSize = 11,
                FontWeight = FontWeight.Bold,
                Foreground = ParseBrush("#38BDF8", "#38BDF8"),
                VerticalAlignment = VerticalAlignment.Center
            });

            Grid.SetColumn(nameTb, 0);
            Grid.SetColumn(verRow, 1);
            row.Children.Add(nameTb);
            row.Children.Add(verRow);

            ModalBodyPanel.Children.Add(new Border
            {
                Background = ParseBrush("#0D0F14", "#0D0F14"),
                BorderBrush = ParseBrush("#1E2230", "#1E2230"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(11, 8),
                Child = row
            });
        }

        ModalBodyScroll.IsVisible = true;
        ModalButtonsPanel.Children.Clear();

        var noBtn = new Button { Classes = { "secondaryPillBtn" }, Content = "No" };
        noBtn.Click += (_, _) => CloseModal();

        var yesBtn = new Button { Classes = { "primaryPillBtn" }, Content = "Yes, Update" };
        yesBtn.Click += async (_, _) =>
        {
            CloseModal();
            await RunBulkInstallAsync(updates.Select(u => u.Tool).ToList(), isUpdate: true);
        };

        ModalButtonsPanel.Children.Add(noBtn);
        ModalButtonsPanel.Children.Add(yesBtn);
        ModalOverlay.IsVisible = true;
    }

    private void ShowInfoModal(string title, string message)
    {
        ModalDialogBorder.MaxWidth = 560;
        ModalBodyScroll.MaxHeight = 260;
        ModalTitleText.Text = title;
        ModalMessageText.Text = message;
        ModalBodyPanel.Children.Clear();
        ModalBodyScroll.IsVisible = false;
        ModalButtonsPanel.Children.Clear();

        var okBtn = new Button { Classes = { "primaryPillBtn" }, Content = "OK" };
        okBtn.Click += (_, _) => CloseModal();
        ModalButtonsPanel.Children.Add(okBtn);
        ModalOverlay.IsVisible = true;
    }

    private void CloseModal()
    {
        ModalOverlay.IsVisible = false;
        ModalDialogBorder.MaxWidth = 560;
        ModalBodyScroll.MaxHeight = 260;
        ModalBodyPanel.Children.Clear();
        ModalButtonsPanel.Children.Clear();
    }

    private void ShowLinkToolModal(ToolchainToolDef tool, string? currentPath)
    {
        ModalDialogBorder.MaxWidth = 560;
        ModalBodyScroll.MaxHeight = 260;
        ModalTitleText.Text = $"Link External · {tool.Name}";
        ModalMessageText.Text = "Point Kiln to an existing installation folder or executable on your machine. Kiln will track this path without copying files.";
        ModalBodyPanel.Children.Clear();
        ModalButtonsPanel.Children.Clear();

        var pathBox = new TextBox
        {
            Text = currentPath ?? "",
            Watermark = "Path to existing tool folder or executable...",
            Background = ParseBrush("#0D0F14", "#0D0F14"),
            Foreground = ParseBrush("#F8FAFC", "#F8FAFC"),
            BorderBrush = ParseBrush("#272A35", "#272A35"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(9, 6),
            FontSize = 12,
            MinHeight = 32
        };

        var pickRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,6,Auto,6,Auto") };
        Grid.SetColumn(pathBox, 0);
        pickRow.Children.Add(pathBox);

        Button folderBtn = MakeCompactButton("Folder...", isPrimary: false);
        folderBtn.Click += async (_, _) =>
        {
            TopLevel? top = TopLevel.GetTopLevel(this);
            if (top?.StorageProvider is null) return;
            IReadOnlyList<IStorageFolder> picked = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = $"Select {tool.Name} Folder",
                AllowMultiple = false
            });
            string? local = picked.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(local)) pathBox.Text = local;
        };
        Grid.SetColumn(folderBtn, 2);
        pickRow.Children.Add(folderBtn);

        Button fileBtn = MakeCompactButton("File...", isPrimary: false);
        fileBtn.Click += async (_, _) =>
        {
            TopLevel? top = TopLevel.GetTopLevel(this);
            if (top?.StorageProvider is null) return;
            IReadOnlyList<IStorageFile> picked = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = $"Select {tool.Name} Executable or Archive",
                AllowMultiple = false
            });
            string? local = picked.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(local)) pathBox.Text = local;
        };
        Grid.SetColumn(fileBtn, 4);
        pickRow.Children.Add(fileBtn);

        ModalBodyPanel.Children.Add(pickRow);

        var errText = new TextBlock
        {
            IsVisible = false,
            FontSize = 11.5,
            Foreground = ParseBrush("#FCA5A5", "#FCA5A5"),
            TextWrapping = TextWrapping.Wrap
        };
        ModalBodyPanel.Children.Add(errText);

        if (tool.ExpectedMarkerFiles.Length > 0)
        {
            ModalBodyPanel.Children.Add(new TextBlock
            {
                Text = $"Expected executable/marker: {string.Join(", ", tool.ExpectedMarkerFiles)}",
                FontSize = 11,
                Foreground = ParseBrush("#64748B", "#64748B"),
                TextWrapping = TextWrapping.Wrap
            });
        }

        ModalBodyScroll.IsVisible = true;

        var cancelBtn = new Button { Classes = { "secondaryPillBtn" }, Content = "Cancel" };
        cancelBtn.Click += (_, _) => CloseModal();

        var saveBtn = new Button { Classes = { "primaryPillBtn" }, Content = "Save Link" };
        saveBtn.Click += (_, _) =>
        {
            try
            {
                _toolchain.LinkExternalTool(tool, pathBox.Text ?? "", _hubRoot);
                _toolErrorNotes.Remove(tool.Id);
                CloseModal();
                RenderToolchainSection();
                ShowBanner($"Linked {tool.Name} to external path: {pathBox.Text?.Trim()}", isError: false);
                ToolchainChanged?.Invoke();
            }
            catch (Exception ex)
            {
                errText.Text = ex.Message;
                errText.IsVisible = true;
            }
        };

        ModalButtonsPanel.Children.Add(cancelBtn);
        ModalButtonsPanel.Children.Add(saveBtn);
        ModalOverlay.IsVisible = true;
    }

    private void CancelToolJob(string toolId)
    {
        if (_toolJobs.TryGetValue(toolId, out ActiveToolJob? job))
        {
            job.IsCancelling = true;
            if (job.CancelButtonControl is not null)
            {
                job.CancelButtonControl.Content = "Cancelling...";
                job.CancelButtonControl.IsEnabled = false;
            }
            if (job.StatusTextControl is not null)
            {
                job.StatusTextControl.Text = "Cancelling...";
                job.StatusTextControl.Foreground = ParseBrush("#FCA5A5", "#FCA5A5");
            }
            try { job.Cts.Cancel(); } catch { }
        }
    }

    private void ShowBanner(string message, bool isError)
    {
        ToolchainBannerText.Text = message;
        ToolchainBannerBorder.Background = isError ? ParseBrush("#241217", "#241217") : ParseBrush("#0F1D2E", "#0F1D2E");
        ToolchainBannerBorder.BorderBrush = isError ? ParseBrush("#DC2626", "#DC2626") : ParseBrush("#2563EB", "#2563EB");
        ToolchainBannerBorder.IsVisible = true;
    }

    private void HideBanner()
    {
        ToolchainBannerBorder.IsVisible = false;
        ToolchainBannerText.Text = "";
    }

    private static void AppendProgressOrError(StackPanel leftCol, ActiveToolJob? activeJob, bool hasErrNote, string? errNote)
    {
        if (activeJob is not null)
        {
            var progressStack = new StackPanel
            {
                Spacing = 4,
                Margin = new Thickness(0, 4, 0, 0)
            };
            var progressBar = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = Math.Clamp(activeJob.Progress.Percent, 0, 100),
                IsIndeterminate = activeJob.Progress.IsIndeterminate,
                Height = 5,
                CornerRadius = new CornerRadius(3),
                Background = ParseBrush("#1A1E2B", "#1A1E2B"),
                Foreground = ParseBrush("#38BDF8", "#38BDF8")
            };
            var statusText = new TextBlock
            {
                Text = activeJob.IsCancelling ? "Cancelling..." : activeJob.Progress.Message,
                FontSize = 11.5,
                Foreground = ParseBrush(activeJob.IsCancelling ? "#FCA5A5" : "#38BDF8", "#38BDF8"),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            activeJob.ProgressBarControl = progressBar;
            activeJob.StatusTextControl = statusText;

            progressStack.Children.Add(progressBar);
            progressStack.Children.Add(statusText);
            leftCol.Children.Add(progressStack);
        }
        else if (hasErrNote && !string.IsNullOrWhiteSpace(errNote))
        {
            leftCol.Children.Add(new TextBlock
            {
                Text = errNote,
                FontSize = 11.5,
                Foreground = ParseBrush("#F87171", "#F87171"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0)
            });
        }
    }

    private static StackPanel MakeSectionHeader(string title, int count, string accentHex)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Margin = new Thickness(2, 2, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(new TextBlock
        {
            Text = $"{title} · {count}",
            FontSize = 10.5,
            FontWeight = FontWeight.Bold,
            LetterSpacing = 0.8,
            Foreground = ParseBrush(accentHex, "#94A3B8"),
            VerticalAlignment = VerticalAlignment.Center
        });
        return row;
    }

    private static Border MakeChip(string text, string bgHex, string bdHex, string fgHex) => new()
    {
        Background = ParseBrush(bgHex, "#161821"),
        BorderBrush = ParseBrush(bdHex, "#272A35"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(4),
        Padding = new Thickness(6, 1.5),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock
        {
            Text = text,
            FontSize = 9.5,
            FontWeight = FontWeight.Bold,
            Foreground = ParseBrush(fgHex, "#CBD5E1")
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
            btn.Background = ParseBrush("#241217", "#241217");
            btn.BorderBrush = ParseBrush("#991B1B", "#991B1B");
            btn.Foreground = ParseBrush("#FCA5A5", "#FCA5A5");
        }
        return btn;
    }

    private sealed record AgentDocEntry(
        string Name,
        string Badge,
        string BadgeBgHex,
        string BadgeBorderHex,
        string BadgeFgHex,
        string Description,
        string FullPath,
        bool IsDirectory = false);

    private sealed record AgentPromptEntry(
        string Title,
        string Description,
        string SourceSubtitle,
        string SourceRelativePath,
        Func<string> BuildPrompt);

    private void RenderAgentsPanel()
    {
        string golemRoot = !string.IsNullOrWhiteSpace(_workspaceRegistry.GolemRoot)
            ? _workspaceRegistry.GolemRoot
            : (!string.IsNullOrWhiteSpace(_hubRoot) ? _hubRoot : AppContext.BaseDirectory);
        string agentDocsDir = Path.Combine(golemRoot, "agent_docs");
        string extrasDir = Path.Combine(agentDocsDir, "extras");

        var docItems = new List<AgentDocEntry>
        {
            new(
                "AGENTS.md",
                "Standing Rules",
                "#2A1F0D", "#B45309", "#FCD34D",
                "Auto-loaded workspace boundaries, anti-cheat rules, and verification gates.",
                Path.Combine(golemRoot, "AGENTS.md")),
            new(
                "FOR_AGENTS.md",
                "Entrypoint Router",
                "#0B2018", "#059669", "#6EE7B7",
                "Agent entrypoint with Golden Rules and topic guide links.",
                _workspaceRegistry.ForAgentsPath),
            new(
                "golem_context.json",
                "Live Auto-Synced",
                "#0F223A", "#0284C7", "#7DD3FC",
                "Auto-synced JSON snapshot of paths, tools, and project progress.",
                _workspaceRegistry.ContextFilePath),
            new(
                "agent_docs/SEMANTIC_WORKFLOW.md",
                "Decomp Guide",
                "#0B2018", "#059669", "#6EE7B7",
                "Stages 0–5 clean C99 decompilation and telemetry rules.",
                Path.Combine(agentDocsDir, "SEMANTIC_WORKFLOW.md")),
            new(
                "agent_docs/PC_PORT_WORKFLOW.md",
                "PC Port Guide",
                "#172038", "#2563EB", "#93C5FD",
                "Universal native PC port standards, F1/F8/F12 rules, and deploy pipeline.",
                Path.Combine(agentDocsDir, "PC_PORT_WORKFLOW.md")),
            new(
                "agent_docs/MODDING_WORKFLOW.md",
                "Modding Guide",
                "#0D2B2A", "#14B8A6", "#5EEAD4",
                "3-path modding guide: Official Mod SDK contracts, Recomp Forks & tunables.",
                Path.Combine(agentDocsDir, "MODDING_WORKFLOW.md")),
            new(
                "agent_docs/GDDS.md",
                "GDDS Index",
                "#261835", "#9333EA", "#D8B4FE",
                "Gaming Dewey Decimal catalog (000–600) across N64, PS1, PS2, and PC.",
                Path.Combine(agentDocsDir, "GDDS.md")),
            new(
                "agent_docs/TOOLCHAIN_REFERENCE.md",
                "Tools Catalog",
                "#1F1936", "#7C3AED", "#C4B5FD",
                "Catalog of every managed, bundled, and optional tool across all 6 scopes.",
                Path.Combine(agentDocsDir, "TOOLCHAIN_REFERENCE.md")),
            new(
                "agent_docs/CLI_AND_SYNC.md",
                "CLI Reference",
                "#1E2230", "#475569", "#CBD5E1",
                "Headless CLI commands (--mod-*, --ensure-toolchain), GUI flags, and schema.",
                Path.Combine(agentDocsDir, "CLI_AND_SYNC.md")),
            new(
                "agent_docs/extras/",
                "Deep-Dive Codex",
                "#261835", "#9333EA", "#D8B4FE",
                "N64/PS1/PC GDDS books & PS2 renderer/IOP playbooks.",
                extrasDir,
                IsDirectory: true)
        };

        AgentDocsHeaderText.Text = $"AGENT DOCS & LIVE CONTEXT · {docItems.Count}";
        AgentDocsListPanel.Children.Clear();
        foreach (AgentDocEntry doc in docItems)
        {
            AgentDocsListPanel.Children.Add(BuildAgentDocCard(doc));
        }

        GameCanvasSnapshot previewSnap = GetPreviewSnapshot();
        string effectiveHubRoot = !string.IsNullOrWhiteSpace(golemRoot) ? golemRoot : _hubRoot;
        ModProjectEntry previewMod = _workspaceRegistry.LoadConfig().ModProjects.FirstOrDefault()
            ?? new ModProjectEntry
            {
                Title = previewSnap.Title,
                Origin = ModOriginIds.CommunitySdkMod,
                ModApproach = ModApproachIds.SdkNative,
                WorkspaceRoot = Path.Combine(effectiveHubRoot, "mods", previewSnap.Title),
                VanillaPath = Path.Combine(effectiveHubRoot, "mods", previewSnap.Title, "Vanilla"),
                ModdedPath = Path.Combine(effectiveHubRoot, "mods", previewSnap.Title, "Modded"),
                WorkshopPath = Path.Combine(effectiveHubRoot, "mods", previewSnap.Title, "workshop"),
                UpstreamPortUrl = "https://github.com/owner/port"
            };

        AgentPromptsSubtitleText.Text = _activeSnapshot is not null
            ? $"Preview targets \"{_activeSnapshot.Title}\" ({_activeSnapshot.PlatformId.ToUpperInvariant()})."
            : "Preview uses a sample game / mod.";

        var promptItems = new List<AgentPromptEntry>
        {
            new(
                "Generate Decomp Prompt",
                "Autonomous Stages 0–5 zero-cheat decomp mission with verify gates.",
                "FullRunPromptService.BuildDecompPrompt() · src/Kiln/Services/FullRunPromptService.cs",
                Path.Combine("src", "Kiln", "Services", "FullRunPromptService.cs"),
                () => FullRunPromptService.BuildDecompPrompt(previewSnap, effectiveHubRoot, _toolchain, null, _workspaceRegistry.GetDownloadToolsAsNeeded())),
            new(
                "Generate PC Port Prompt",
                "Autonomous PC port build with 30-second live smoke-test loop.",
                "FullRunPromptService.BuildPcPortPrompt() · src/Kiln/Services/FullRunPromptService.cs",
                Path.Combine("src", "Kiln", "Services", "FullRunPromptService.cs"),
                () => FullRunPromptService.BuildPcPortPrompt(previewSnap, effectiveHubRoot, _toolchain, null, _workspaceRegistry.GetDownloadToolsAsNeeded())),
            new(
                "Generate Mod Prompt",
                "Context-aware modding prompt (Official Mod SDK, Recomp Fork, or Proxy DLL).",
                "FullRunPromptService.BuildModPrompt() · src/Kiln/Services/FullRunPromptService.cs",
                Path.Combine("src", "Kiln", "Services", "FullRunPromptService.cs"),
                () => FullRunPromptService.BuildModPrompt(previewMod, new ModDiffSummary(), effectiveHubRoot, _toolchain)),
            new(
                "Appraise Port SDK Prompt",
                "Inspects a community port's loader/docs to lock in workshop/mod_contract.json.",
                "FullRunPromptService.BuildAppraisePortSdkPrompt() · src/Kiln/Services/FullRunPromptService.cs",
                Path.Combine("src", "Kiln", "Services", "FullRunPromptService.cs"),
                () => FullRunPromptService.BuildAppraisePortSdkPrompt(previewMod, effectiveHubRoot)),
            new(
                "Copy AI Handoff",
                "General workspace handshake with paths and standing rules.",
                "WorkspaceRegistryService.BuildAiHandoffPrompt() · src/Kiln/Services/WorkspaceRegistryService.cs",
                Path.Combine("src", "Kiln", "Services", "WorkspaceRegistryService.cs"),
                () => _workspaceRegistry.BuildAiHandoffPrompt(effectiveHubRoot)),
            new(
                "Copy LLM Prompt (Bug Reports)",
                "Bundles selected F12 bug reports and unpacked files for triage.",
                "PortBugReportService.BuildPromptForSelectedReports() · src/Kiln/Services/PortBugReportService.cs",
                Path.Combine("src", "Kiln", "Services", "PortBugReportService.cs"),
                () => BuildBugReportPreviewPrompt(previewSnap, effectiveHubRoot))
        };
        AgentPromptsHeaderText.Text = $"PROMPT GENERATORS & LOGIC · {promptItems.Count}";

        AgentPromptsListPanel.Children.Clear();
        foreach (AgentPromptEntry prompt in promptItems)
        {
            AgentPromptsListPanel.Children.Add(BuildAgentPromptCard(prompt, golemRoot));
        }
    }

    private Border BuildAgentDocCard(AgentDocEntry doc)
    {
        bool exists = doc.IsDirectory ? Directory.Exists(doc.FullPath) : File.Exists(doc.FullPath);

        var leftCol = new StackPanel
        {
            Spacing = 2,
            Margin = new Thickness(0, 0, 14, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        var titleRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleRow.Children.Add(new TextBlock
        {
            Text = doc.Name,
            FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
            FontSize = 12.5,
            FontWeight = FontWeight.Bold,
            Foreground = ParseBrush("#F8FAFC", "#F8FAFC"),
            VerticalAlignment = VerticalAlignment.Center
        });
        titleRow.Children.Add(MakeChip(doc.Badge, doc.BadgeBgHex, doc.BadgeBorderHex, doc.BadgeFgHex));

        if (doc.IsDirectory && exists)
        {
            int fileCount = 0;
            try
            {
                fileCount = Directory.EnumerateFiles(doc.FullPath, "*", SearchOption.AllDirectories).Count();
            }
            catch { }
            titleRow.Children.Add(MakeChip($"{fileCount} files", "#161821", "#272A35", "#94A3B8"));
        }
        else if (!exists)
        {
            titleRow.Children.Add(MakeChip("Missing", "#2A1F0D", "#B45309", "#FCD34D"));
        }

        leftCol.Children.Add(titleRow);
        leftCol.Children.Add(new TextBlock
        {
            Text = doc.Description,
            FontSize = 11.5,
            Foreground = ParseBrush("#94A3B8", "#94A3B8"),
            TextWrapping = TextWrapping.Wrap
        });

        Button openBtn = MakeCompactButton("Open", isPrimary: false);
        openBtn.IsEnabled = exists;
        openBtn.VerticalAlignment = VerticalAlignment.Center;
        openBtn.Click += (_, _) => OpenFileOrFolder(doc.FullPath, doc.IsDirectory);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(leftCol, 0);
        Grid.SetColumn(openBtn, 1);
        grid.Children.Add(leftCol);
        grid.Children.Add(openBtn);

        var card = new Border
        {
            Background = ParseBrush("#0D0F14", "#0D0F14"),
            BorderBrush = ParseBrush("#1E2230", "#1E2230"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 9),
            Child = grid
        };
        ToolTip.SetTip(card, doc.FullPath);
        return card;
    }

    private Border BuildAgentPromptCard(AgentPromptEntry prompt, string golemRoot)
    {
        string sourceFull = Path.Combine(golemRoot, prompt.SourceRelativePath);
        bool sourceExists = File.Exists(sourceFull);

        var leftCol = new StackPanel
        {
            Spacing = 2,
            Margin = new Thickness(0, 0, 14, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        leftCol.Children.Add(new TextBlock
        {
            Text = prompt.Title,
            FontSize = 13,
            FontWeight = FontWeight.Bold,
            Foreground = ParseBrush("#F8FAFC", "#F8FAFC")
        });

        leftCol.Children.Add(new TextBlock
        {
            Text = prompt.Description,
            FontSize = 11.5,
            Foreground = ParseBrush("#94A3B8", "#94A3B8"),
            TextWrapping = TextWrapping.Wrap
        });

        var actionRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };

        Button previewBtn = MakeCompactButton("Preview Prompt", isPrimary: true);
        previewBtn.Click += (_, _) =>
        {
            try
            {
                string rendered = prompt.BuildPrompt();
                ShowPromptPreviewModal(prompt.Title, prompt.SourceSubtitle, rendered, sourceExists ? sourceFull : null);
            }
            catch (Exception ex)
            {
                ShowInfoModal("Prompt Preview Failed", ex.Message);
            }
        };
        actionRow.Children.Add(previewBtn);

        if (sourceExists)
        {
            Button srcBtn = MakeCompactButton("Open Source", isPrimary: false);
            srcBtn.Click += (_, _) => OpenFileOrFolder(sourceFull, isDirectory: false);
            actionRow.Children.Add(srcBtn);
        }

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(leftCol, 0);
        Grid.SetColumn(actionRow, 1);
        grid.Children.Add(leftCol);
        grid.Children.Add(actionRow);

        var card = new Border
        {
            Background = ParseBrush("#0D0F14", "#0D0F14"),
            BorderBrush = ParseBrush("#1E2230", "#1E2230"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 9),
            Child = grid
        };
        if (sourceExists)
        {
            ToolTip.SetTip(card, sourceFull);
        }
        return card;
    }

    private GameCanvasSnapshot GetPreviewSnapshot()
    {
        if (_activeSnapshot is not null)
        {
            return _activeSnapshot;
        }

        string effectiveHub = !string.IsNullOrWhiteSpace(_hubRoot) ? _hubRoot : _workspaceRegistry.GolemRoot;
        return new GameCanvasSnapshot
        {
            PlatformId = PlatformIds.Ps2,
            Title = "Sample Game",
            RomFilePath = Path.Combine(effectiveHub, "roms", "ps2", "Sample Game.iso"),
            SemanticDir = Path.Combine(effectiveHub, "semantic", "Sample Game"),
            PcPortDir = Path.Combine(effectiveHub, "pc port", "Sample Game"),
            PrimaryPctLabel = "0.0%",
            SecondaryPctLabel = "0.0%"
        };
    }

    private static string BuildBugReportPreviewPrompt(GameCanvasSnapshot snap, string effectiveHubRoot)
    {
        string portDir = !string.IsNullOrWhiteSpace(snap.PcPortDir)
            ? snap.PcPortDir
            : Path.Combine(effectiveHubRoot, "pc port", snap.Title);
        string semDir = !string.IsNullOrWhiteSpace(snap.SemanticDir)
            ? snap.SemanticDir
            : Path.Combine(effectiveHubRoot, "semantic", snap.Title);

        List<PortBugReportItem> existingReports = PortBugReportService.ScanAndUnpackReports(portDir, snap.Title);
        PortBugReportItem? first = existingReports.FirstOrDefault(r => r.Status is "open" or "pinned")
            ?? existingReports.FirstOrDefault();

        if (first is not null)
        {
            return PortBugReportService.BuildPromptForSelectedReports([first]);
        }

        var sampleReport = new PortBugReportItem
        {
            Id = "golem_br-sample_game-00001",
            GameTitle = snap.Title,
            Platform = snap.PlatformId,
            PcPortDir = portDir,
            SemanticDir = semDir,
            Timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss"),
            VBlank = "1234",
            SystemSummary = "Windows x64 · Borderless 1920x1080 · VSync ON",
            PlayerNote = "(Example F12 player report note)",
            UnpackedDir = Path.Combine(portDir, "userdata", "reports", "unpacked", "golem_br-sample_game-00001"),
            Files = ["note.txt", "system.txt", "settings.json", "state.json", "screenshot.jpg", "audio_last20s.wav"]
        };
        return PortBugReportService.BuildPromptForSelectedReports([sampleReport]);
    }

    private void ShowPromptPreviewModal(string title, string subtitle, string promptText, string? sourceFilePath)
    {
        ModalDialogBorder.MaxWidth = 780;
        ModalBodyScroll.MaxHeight = 420;
        ModalTitleText.Text = title;
        ModalMessageText.Text = subtitle;

        ModalBodyPanel.Children.Clear();
        ModalBodyPanel.Children.Add(new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
            FontSize = 11,
            Background = ParseBrush("#0D0F14", "#0D0F14"),
            Foreground = ParseBrush("#E2E8F0", "#E2E8F0"),
            BorderBrush = ParseBrush("#1E2230", "#1E2230"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8),
            Text = promptText
        });
        ModalBodyScroll.IsVisible = true;

        ModalButtonsPanel.Children.Clear();
        if (!string.IsNullOrWhiteSpace(sourceFilePath) && File.Exists(sourceFilePath))
        {
            Button openSrcBtn = MakeCompactButton("Open Source", isPrimary: false);
            openSrcBtn.Click += (_, _) => OpenFileOrFolder(sourceFilePath, isDirectory: false);
            ModalButtonsPanel.Children.Add(openSrcBtn);
        }

        Button copyBtn = MakeCompactButton("Copy Prompt", isPrimary: true);
        copyBtn.Click += async (_, _) =>
        {
            TopLevel? top = TopLevel.GetTopLevel(this);
            if (top?.Clipboard is not null)
            {
                await top.Clipboard.SetTextAsync(promptText);
                ShowBanner($"Copied \"{title}\" prompt to clipboard.", isError: false);
            }
            CloseModal();
        };
        ModalButtonsPanel.Children.Add(copyBtn);

        Button closeBtn = MakeCompactButton("Close", isPrimary: false);
        closeBtn.Click += (_, _) => CloseModal();
        ModalButtonsPanel.Children.Add(closeBtn);

        ModalOverlay.IsVisible = true;
    }

    private void OnPinCustomFirstChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressPinCustomEvent) return;
        bool pinFirst = PinCustomFirstCheckBox.IsChecked == true;
        _workspaceRegistry.SetPinCustomToolchainFirst(pinFirst);
        RenderScopeTabs();
        ToolchainChanged?.Invoke();
    }

    private void OnAddCustomToolClicked(object? sender, RoutedEventArgs e)
        => ShowCustomToolEditorModal(existing: null);

    private void RenderCustomPanel()
    {
        _suppressPinCustomEvent = true;
        try
        {
            PinCustomFirstCheckBox.IsChecked = _workspaceRegistry.GetPinCustomToolchainFirst();
        }
        finally
        {
            _suppressPinCustomEvent = false;
        }

        CustomToolsListPanel.Children.Clear();
        IReadOnlyList<CustomToolchainItem> items = _workspaceRegistry.GetCustomToolchainItems();
        if (items.Count == 0)
        {
            CustomToolsListPanel.Children.Add(new Border
            {
                Background = ParseBrush("#0D0F14", "#0D0F14"),
                BorderBrush = ParseBrush("#1E2230", "#1E2230"),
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
                            Text = "No custom tools added yet",
                            FontSize = 13,
                            FontWeight = FontWeight.Bold,
                            Foreground = ParseBrush("#F8FAFC", "#F8FAFC")
                        },
                        new TextBlock
                        {
                            Text = "Click \"+ Add Custom Tool\" above to register a local executable/folder, GitHub release repo, direct download URL, or Python/pip package. Kiln will track it and expose it in golem_context.json for AI agents.",
                            FontSize = 11.5,
                            Foreground = ParseBrush("#94A3B8", "#94A3B8"),
                            TextWrapping = TextWrapping.Wrap
                        }
                    }
                }
            });
            return;
        }

        CustomToolsListPanel.Children.Add(MakeSectionHeader("CUSTOM TOOLS", items.Count, "#22D3EE"));
        foreach (CustomToolchainItem item in items)
        {
            CustomToolsListPanel.Children.Add(BuildCustomToolCard(item));
        }
    }

    private Border BuildCustomToolCard(CustomToolchainItem item)
    {
        bool isLocal = string.Equals(item.SourceKind, "local", StringComparison.OrdinalIgnoreCase);
        ToolchainToolDef def = item.ToToolDef();
        ToolchainScanResult? scan = isLocal ? null : _toolchain.InspectTool(def, _hubRoot);
        ActiveToolJob? activeJob = null;
        bool hasActiveJob = !isLocal && _toolJobs.TryGetValue(def.Id, out activeJob);
        string? errNote = null;
        bool hasErrNote = !isLocal && _toolErrorNotes.TryGetValue(def.Id, out errNote);

        bool localExists = isLocal
            && !string.IsNullOrWhiteSpace(item.LocalPath)
            && (File.Exists(item.LocalPath) || Directory.Exists(item.LocalPath));

        var leftCol = new StackPanel
        {
            Spacing = 4,
            Margin = new Thickness(0, 0, 14, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        var titleRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleRow.Children.Add(new TextBlock
        {
            Text = item.Name,
            FontSize = 13.5,
            FontWeight = FontWeight.Bold,
            Foreground = ParseBrush("#F8FAFC", "#F8FAFC"),
            VerticalAlignment = VerticalAlignment.Center
        });

        string sourceLabel = (item.SourceKind ?? "local").ToLowerInvariant() switch
        {
            "github" => "GitHub",
            "url" => "Direct URL",
            "pip" => "pip",
            _ => "Local"
        };
        titleRow.Children.Add(MakeChip(sourceLabel, "#0E2433", "#0891B2", "#67E8F9"));

        if (isLocal)
        {
            titleRow.Children.Add(localExists
                ? MakeChip("Ready", "#0B2018", "#059669", "#6EE7B7")
                : MakeChip("Missing", "#2A1F0D", "#B45309", "#FCD34D"));
        }
        else if (scan is not null && scan.Status != ToolchainStatus.NotInstalled)
        {
            titleRow.Children.Add(MakeChip("Installed", "#0B2018", "#059669", "#6EE7B7"));
        }
        leftCol.Children.Add(titleRow);

        string subtitleText = !string.IsNullOrWhiteSpace(item.Description)
            ? item.Description
            : (item.SourceKind ?? "local").ToLowerInvariant() switch
            {
                "github" => $"GitHub Release: {item.GitHubRepo}",
                "url" => $"Download URL: {item.DirectDownloadUrl}",
                "pip" => $"Python packages: {item.PipPackages}",
                _ => "Custom local utility registered with Kiln."
            };

        var descBlock = new TextBlock
        {
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap
        };
        descBlock.Inlines!.Add(new Run(subtitleText)
        {
            Foreground = ParseBrush("#94A3B8", "#94A3B8")
        });

        string? metaDetail = isLocal
            ? (!string.IsNullOrWhiteSpace(item.LocalPath) ? item.LocalPath : null)
            : (scan?.Status == ToolchainStatus.Installed
                ? (!string.IsNullOrWhiteSpace(scan.VersionLabel) ? $"{scan.VersionLabel} · {scan.ResolvedPath}" : scan.ResolvedPath)
                : (item.SourceKind?.ToLowerInvariant() switch
                {
                    "github" => item.GitHubRepo,
                    "url" => item.DirectDownloadUrl,
                    "pip" => item.PipPackages,
                    _ => null
                }));

        if (!string.IsNullOrWhiteSpace(metaDetail))
        {
            descBlock.Inlines.Add(new Run($"  ({metaDetail})")
            {
                Foreground = ParseBrush("#64748B", "#64748B"),
                FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
                FontSize = 10.5
            });
        }
        leftCol.Children.Add(descBlock);

        AppendProgressOrError(leftCol, hasActiveJob ? activeJob : null, hasErrNote, errNote);

        var actionRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };

        if (hasActiveJob && activeJob is not null)
        {
            Button cancelBtn = MakeCompactButton(activeJob.IsCancelling ? "Cancelling..." : "Cancel", isPrimary: false, isDanger: true);
            cancelBtn.IsEnabled = !activeJob.IsCancelling;
            cancelBtn.Click += (_, _) => CancelToolJob(def.Id);
            activeJob.CancelButtonControl = cancelBtn;
            actionRow.Children.Add(cancelBtn);
        }
        else
        {
            if (isLocal)
            {
                if (localExists)
                {
                    Button openBtn = MakeCompactButton("Open", isPrimary: false);
                    openBtn.Click += (_, _) => OpenCustomLocalTarget(item.LocalPath);
                    actionRow.Children.Add(openBtn);
                }
            }
            else if (scan is not null)
            {
                if (!string.IsNullOrWhiteSpace(def.WebsiteUrl))
                {
                    Button siteBtn = MakeCompactButton("Website", isPrimary: false);
                    siteBtn.Click += (_, _) => OpenWebsiteUrl(def.WebsiteUrl);
                    actionRow.Children.Add(siteBtn);
                }

                if (scan.Status == ToolchainStatus.Installed)
                {
                    Button openBtn = MakeCompactButton("Open", isPrimary: false);
                    openBtn.Click += (_, _) => OpenFolderInExplorer(_toolchain.GetToolInstallDir(def));
                    actionRow.Children.Add(openBtn);

                    Button reinstallBtn = MakeCompactButton("Reinstall", isPrimary: false);
                    reinstallBtn.Click += async (_, _) => await RunToolInstallJobAsync(
                        def,
                        (prog, ct) => _toolchain.DownloadAndInstallAsync(def, _hubRoot, prog, ct));
                    actionRow.Children.Add(reinstallBtn);
                }
                else
                {
                    Button dlBtn = MakeCompactButton("Download", isPrimary: true);
                    dlBtn.Click += async (_, _) => await RunToolInstallJobAsync(
                        def,
                        (prog, ct) => _toolchain.DownloadAndInstallAsync(def, _hubRoot, prog, ct));
                    actionRow.Children.Add(dlBtn);
                }
            }

            Button editBtn = MakeCompactButton("Edit", isPrimary: false);
            editBtn.Click += (_, _) => ShowCustomToolEditorModal(item);
            actionRow.Children.Add(editBtn);

            Button removeBtn = MakeCompactButton("Remove", isPrimary: false, isDanger: true);
            removeBtn.Click += (_, _) =>
            {
                _workspaceRegistry.RemoveCustomToolchainItem(item.Id);
                if (!isLocal)
                {
                    _toolchain.RemoveInstalledTool(def);
                }
                _toolErrorNotes.Remove(def.Id);
                RenderToolchainSection();
                ShowBanner($"Removed custom tool \"{item.Name}\".", isError: false);
                ToolchainChanged?.Invoke();
            };
            actionRow.Children.Add(removeBtn);
        }

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(leftCol, 0);
        Grid.SetColumn(actionRow, 1);
        grid.Children.Add(leftCol);
        grid.Children.Add(actionRow);

        var card = new Border
        {
            Background = ParseBrush("#0D0F14", "#0D0F14"),
            BorderBrush = ParseBrush("#1E2230", "#1E2230"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 11),
            Child = grid
        };
        if (!string.IsNullOrWhiteSpace(metaDetail))
        {
            ToolTip.SetTip(card, metaDetail);
        }
        return card;
    }

    private void ShowCustomToolEditorModal(CustomToolchainItem? existing)
    {
        bool isEdit = existing is not null;
        ModalDialogBorder.MaxWidth = 580;
        ModalBodyScroll.MaxHeight = 460;
        ModalTitleText.Text = isEdit ? $"Edit Custom Tool · {existing!.Name}" : "Add Custom Toolchain Item";
        ModalMessageText.Text = isEdit
            ? "Update this custom utility's metadata or source."
            : "Register a local executable/folder, GitHub release, direct download URL, or Python package so Kiln and AI agents can use it.";
        ModalBodyPanel.Children.Clear();
        ModalButtonsPanel.Children.Clear();

        TextBox MakeInput(string text, string watermark) => new()
        {
            Text = text,
            Watermark = watermark,
            Background = ParseBrush("#0D0F14", "#0D0F14"),
            Foreground = ParseBrush("#F8FAFC", "#F8FAFC"),
            BorderBrush = ParseBrush("#272A35", "#272A35"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(9, 6),
            FontSize = 12,
            MinHeight = 32
        };

        TextBlock MakeFieldLabel(string label) => new()
        {
            Text = label,
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ParseBrush("#CBD5E1", "#CBD5E1"),
            Margin = new Thickness(0, 2, 0, 0)
        };

        TextBox nameBox = MakeInput(existing?.Name ?? "", "e.g. RenderDoc, Asset Studio, or Custom Extractor");
        TextBox descBox = MakeInput(existing?.Description ?? "", "Optional notes about what this tool does or how agents should use it");

        string[] sourceKinds = ["local", "github", "url", "pip"];
        string[] sourceLabels =
        [
            "Local File / Folder",
            "GitHub Release",
            "Direct Download URL",
            "Python / pip Package (via uv)"
        ];
        int initialKindIdx = Math.Max(0, Array.IndexOf(sourceKinds, (existing?.SourceKind ?? "local").ToLowerInvariant()));

        var kindCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = ParseBrush("#0D0F14", "#0D0F14"),
            Foreground = ParseBrush("#F8FAFC", "#F8FAFC"),
            BorderBrush = ParseBrush("#272A35", "#272A35"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            FontSize = 12,
            MinHeight = 32
        };
        foreach (string label in sourceLabels)
        {
            kindCombo.Items.Add(label);
        }
        kindCombo.SelectedIndex = initialKindIdx;

        // Local inputs
        TextBox localPathBox = MakeInput(existing?.LocalPath ?? "", "Path to .exe, script, or tool folder...");
        var localPickRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,6,Auto,6,Auto") };
        Grid.SetColumn(localPathBox, 0);
        localPickRow.Children.Add(localPathBox);

        Button pickFileBtn = MakeCompactButton("File...", isPrimary: false);
        pickFileBtn.Click += async (_, _) =>
        {
            TopLevel? top = TopLevel.GetTopLevel(this);
            if (top?.StorageProvider is null) return;
            IReadOnlyList<IStorageFile> picked = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Select Tool Executable or File",
                AllowMultiple = false
            });
            string? local = picked.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(local))
            {
                localPathBox.Text = local;
                if (string.IsNullOrWhiteSpace(nameBox.Text))
                {
                    nameBox.Text = Path.GetFileNameWithoutExtension(local);
                }
            }
        };
        Grid.SetColumn(pickFileBtn, 2);
        localPickRow.Children.Add(pickFileBtn);

        Button pickFolderBtn = MakeCompactButton("Folder...", isPrimary: false);
        pickFolderBtn.Click += async (_, _) =>
        {
            TopLevel? top = TopLevel.GetTopLevel(this);
            if (top?.StorageProvider is null) return;
            IReadOnlyList<IStorageFolder> picked = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Select Tool Folder",
                AllowMultiple = false
            });
            string? local = picked.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(local))
            {
                localPathBox.Text = local;
                if (string.IsNullOrWhiteSpace(nameBox.Text))
                {
                    nameBox.Text = Path.GetFileName(local.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                }
            }
        };
        Grid.SetColumn(pickFolderBtn, 4);
        localPickRow.Children.Add(pickFolderBtn);

        var localSection = new StackPanel
        {
            Spacing = 6,
            Children = { MakeFieldLabel("Local Path"), localPickRow }
        };

        // GitHub inputs
        TextBox ghRepoBox = MakeInput(existing?.GitHubRepo ?? "", "owner/repo (or full https://github.com/owner/repo URL)");
        TextBox ghRegexBox = MakeInput(existing?.AssetRegex ?? "", "Optional asset regex, e.g. (?i)win64.*\\.zip$");
        var githubSection = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                MakeFieldLabel("GitHub Repository"),
                ghRepoBox,
                MakeFieldLabel("Release Asset Filter (Optional)"),
                ghRegexBox
            }
        };

        // Direct URL input
        TextBox directUrlBox = MakeInput(existing?.DirectDownloadUrl ?? "", "https://example.com/tool-win64.zip");
        var urlSection = new StackPanel
        {
            Spacing = 6,
            Children = { MakeFieldLabel("Direct Download URL"), directUrlBox }
        };

        // Pip input
        TextBox pipBox = MakeInput(existing?.PipPackages ?? "", "Space-separated package names, e.g. capstone keystone-engine");
        var pipSection = new StackPanel
        {
            Spacing = 6,
            Children = { MakeFieldLabel("PyPI Package(s)"), pipBox }
        };

        TextBox websiteBox = MakeInput(existing?.WebsiteUrl ?? "", "Optional docs/homepage URL");

        void SyncSourceVisibility()
        {
            int idx = Math.Clamp(kindCombo.SelectedIndex, 0, sourceKinds.Length - 1);
            localSection.IsVisible = idx == 0;
            githubSection.IsVisible = idx == 1;
            urlSection.IsVisible = idx == 2;
            pipSection.IsVisible = idx == 3;
        }
        kindCombo.SelectionChanged += (_, _) => SyncSourceVisibility();
        SyncSourceVisibility();

        var errText = new TextBlock
        {
            IsVisible = false,
            FontSize = 11.5,
            Foreground = ParseBrush("#FCA5A5", "#FCA5A5"),
            TextWrapping = TextWrapping.Wrap
        };

        ModalBodyPanel.Children.Add(MakeFieldLabel("Tool Name"));
        ModalBodyPanel.Children.Add(nameBox);
        ModalBodyPanel.Children.Add(MakeFieldLabel("Description (Optional)"));
        ModalBodyPanel.Children.Add(descBox);
        ModalBodyPanel.Children.Add(MakeFieldLabel("Source Type"));
        ModalBodyPanel.Children.Add(kindCombo);
        ModalBodyPanel.Children.Add(localSection);
        ModalBodyPanel.Children.Add(githubSection);
        ModalBodyPanel.Children.Add(urlSection);
        ModalBodyPanel.Children.Add(pipSection);
        ModalBodyPanel.Children.Add(MakeFieldLabel("Website URL (Optional)"));
        ModalBodyPanel.Children.Add(websiteBox);
        ModalBodyPanel.Children.Add(errText);
        ModalBodyScroll.IsVisible = true;

        var cancelBtn = new Button { Classes = { "secondaryPillBtn" }, Content = "Cancel" };
        cancelBtn.Click += (_, _) => CloseModal();

        var saveBtn = new Button { Classes = { "primaryPillBtn" }, Content = isEdit ? "Save Changes" : "Save Tool" };
        saveBtn.Click += (_, _) =>
        {
            string name = (nameBox.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                errText.Text = "Please enter a tool name.";
                errText.IsVisible = true;
                return;
            }

            int idx = Math.Clamp(kindCombo.SelectedIndex, 0, sourceKinds.Length - 1);
            string chosenKind = sourceKinds[idx];

            switch (chosenKind)
            {
                case "local" when string.IsNullOrWhiteSpace(localPathBox.Text):
                    errText.Text = "Please choose or paste a local file or folder path.";
                    errText.IsVisible = true;
                    return;
                case "github":
                {
                    string repo = CustomToolchainItem.NormalizeGitHubRepo(ghRepoBox.Text);
                    if (string.IsNullOrWhiteSpace(repo) || !repo.Contains('/'))
                    {
                        errText.Text = "Please enter a GitHub repository in owner/repo format.";
                        errText.IsVisible = true;
                        return;
                    }
                    break;
                }
                case "url":
                {
                    string dlUrl = (directUrlBox.Text ?? "").Trim();
                    if (!Uri.TryCreate(dlUrl, UriKind.Absolute, out Uri? parsed)
                        || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
                    {
                        errText.Text = "Please enter a valid http:// or https:// download URL.";
                        errText.IsVisible = true;
                        return;
                    }
                    break;
                }
                case "pip" when string.IsNullOrWhiteSpace(pipBox.Text):
                    errText.Text = "Please enter at least one PyPI package name.";
                    errText.IsVisible = true;
                    return;
            }

            CustomToolchainItem saved = _workspaceRegistry.SaveCustomToolchainItem(new CustomToolchainItem
            {
                Id = existing?.Id ?? "",
                Name = name,
                Description = (descBox.Text ?? "").Trim(),
                SourceKind = chosenKind,
                LocalPath = (localPathBox.Text ?? "").Trim().Trim('"'),
                GitHubRepo = CustomToolchainItem.NormalizeGitHubRepo(ghRepoBox.Text),
                AssetRegex = (ghRegexBox.Text ?? "").Trim(),
                DirectDownloadUrl = (directUrlBox.Text ?? "").Trim(),
                PipPackages = (pipBox.Text ?? "").Trim(),
                WebsiteUrl = (websiteBox.Text ?? "").Trim(),
                AddedAtUtc = existing?.AddedAtUtc
            });

            CloseModal();
            RenderToolchainSection();
            ShowBanner($"{(isEdit ? "Updated" : "Added")} custom tool \"{saved.Name}\".", isError: false);
            ToolchainChanged?.Invoke();
        };

        ModalButtonsPanel.Children.Add(cancelBtn);
        ModalButtonsPanel.Children.Add(saveBtn);
        ModalOverlay.IsVisible = true;
    }

    private static void OpenCustomLocalTarget(string? rawPath)
    {
        string path = (rawPath ?? "").Trim();
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (Directory.Exists(path))
            {
                OpenFolderInExplorer(path);
            }
            else if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"/select,\"{path}\"", UseShellExecute = true });
            }
        }
        catch { }
    }

    private static void OpenWebsiteUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch { }
    }

    private static void OpenFolderInExplorer(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{dir}\"", UseShellExecute = true });
            }
        }
        catch { }
    }

    private void OpenFileOrFolder(string path, bool isDirectory)
    {
        if (isDirectory)
        {
            if (Directory.Exists(path))
            {
                OpenFolderInExplorer(path);
                return;
            }
        }
        else if (File.Exists(path))
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
                return;
            }
            catch { }
        }
        OpenFolderInExplorer(_workspaceRegistry.GolemRoot);
    }

    private void OnOpenAgentDocsFolderClicked(object? sender, RoutedEventArgs e)
    {
        string docsDir = Path.Combine(_workspaceRegistry.GolemRoot, "agent_docs");
        OpenFolderInExplorer(Directory.Exists(docsDir) ? docsDir : _workspaceRegistry.GolemRoot);
    }

    private async void OnCopyAiHandoffClicked(object? sender, RoutedEventArgs e)
    {
        string prompt = _workspaceRegistry.BuildAiHandoffPrompt(_hubRoot);
        TopLevel? top = TopLevel.GetTopLevel(this);
        if (top?.Clipboard is not null)
        {
            await top.Clipboard.SetTextAsync(prompt);
            ShowBanner("Copied AI Handoff prompt to clipboard (references FOR_AGENTS.md and golem_context.json).", isError: false);
        }
        else
        {
            ShowBanner($"AI context is ready at {_workspaceRegistry.ContextFilePath}", isError: false);
        }
    }

    private void OnOpenGolemFolderClicked(object? sender, RoutedEventArgs e)
        => OpenFolderInExplorer(_workspaceRegistry.GolemRoot);

    private static IBrush ParseBrush(string hex, string fallback)
    {
        try { return new SolidColorBrush(Color.Parse(hex)); }
        catch { return new SolidColorBrush(Color.Parse(fallback)); }
    }
}
