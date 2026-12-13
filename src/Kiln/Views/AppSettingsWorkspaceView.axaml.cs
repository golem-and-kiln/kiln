using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using DecompObserver.Models;
using DecompObserver.Services;

namespace DecompObserver.Views;

public partial class AppSettingsWorkspaceView : UserControl
{
    public const string SectionToolchain = "toolchain";
    public const string SectionLibrary = "library";
    public const string SectionScanning = "scanning";
    public const string SectionSnapshots = "snapshots";
    public const string SectionBugReports = "bugreports";
    public const string SectionGolemPlay = "golemplay";
    public const string SectionAbout = "about";

    private WorkspaceRegistryService _registry = new();
    private bool _loading;
    private bool _suppressScrollSpy;
    private string _activeSectionId = SectionToolchain;
    private CancellationTokenSource? _scrapeCts;
    private CancellationTokenSource? _sendAllSavesCts;
    private bool _isKeyVisible;
    private readonly DispatcherTimer _savedClearTimer;

    public event Action? SettingsChanged;
    public event Action? OpenToolchainRequested;
    public event Func<IProgress<GameScrapeProgress>, CancellationToken, Task<BulkScrapeSummary>>? ScrapeMissingRequested;
    public event Func<string?, IProgress<(int Current, int Total, string Message)>, CancellationToken, Task<BulkSaveSendSummary>>? SendAllSavesRequested;
    public Func<List<HandheldSendTarget>>? ResolveSendTargets;
    public Func<(long TotalBytes, int ReportCount)>? ResolveBugArchiveStats;
    public Func<(int ClearedReports, long FreedBytes, int FailedCount)>? ClearBugArchiveRequested;

    public bool IsRecursiveSearchEnabled => RecursiveSearchToggle?.IsChecked == true;
    public bool IsDownloadToolsAsNeededEnabled => DownloadToolsAsNeededCheckBox?.IsChecked == true;
    public int SnapshotReminderDays => _registry.GetModSnapshotStalenessDays();
    public string ActiveSectionId => _activeSectionId;
    public bool HasSteamGridDbApiKey => !string.IsNullOrWhiteSpace(_registry.GetSteamGridDbApiKey());
    public bool IsScrapeMissingButtonVisible => ScrapeMissingBtn?.IsVisible == true;
    public bool IsSendAllSavesButtonVisible => SendAllSavesBtn?.IsVisible == true;
    public bool IsClearBugArchiveButtonVisible => ClearBugArchiveBtn?.IsVisible == true;
    public string BugArchiveSizeLabel => BugArchiveSizeText?.Text ?? "";

    public AppSettingsWorkspaceView()
    {
        InitializeComponent();

        _savedClearTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
        _savedClearTimer.Tick += (_, _) =>
        {
            _savedClearTimer.Stop();
            if (SettingsSavedText is not null)
            {
                SettingsSavedText.Text = "";
            }
        };
    }

    public void Bind(WorkspaceRegistryService registry)
    {
        _registry = registry;
        _loading = true;
        try
        {
            if (DownloadToolsAsNeededCheckBox is not null)
            {
                DownloadToolsAsNeededCheckBox.IsChecked = _registry.GetDownloadToolsAsNeeded();
            }
            if (RecursiveSearchToggle is not null)
            {
                RecursiveSearchToggle.IsChecked = _registry.GetSearchFoldersRecursively();
            }
            if (SnapshotReminderDaysBox is not null)
            {
                SnapshotReminderDaysBox.Text = _registry.GetModSnapshotStalenessDays().ToString(CultureInfo.InvariantCulture);
            }
            if (WorkspaceRootPathText is not null)
            {
                WorkspaceRootPathText.Text = _registry.GolemRoot;
            }
            string existingKey = _registry.GetSteamGridDbApiKey();
            if (SgdbApiKeyBox is not null)
            {
                SgdbApiKeyBox.Text = existingKey;
            }
            UpdateSgdbKeyStatus(!string.IsNullOrWhiteSpace(existingKey));
            RefreshBugArchiveUi();
            RefreshGolemPlayPairingUi();
            SetActiveTocButton(_activeSectionId);
        }
        finally
        {
            _loading = false;
        }
    }

    public void SetDownloadToolsAsNeeded(bool enabled)
    {
        if (DownloadToolsAsNeededCheckBox is not null)
        {
            DownloadToolsAsNeededCheckBox.IsChecked = enabled;
        }
        else
        {
            _registry.SetDownloadToolsAsNeeded(enabled);
        }
    }

    public void SetRecursiveSearch(bool enabled)
    {
        if (RecursiveSearchToggle is not null)
        {
            RecursiveSearchToggle.IsChecked = enabled;
        }
        else
        {
            _registry.SetSearchFoldersRecursively(enabled);
        }
    }

    public void SetSnapshotReminderDays(int days)
    {
        _registry.SetModSnapshotStalenessDays(days);
        int saved = _registry.GetModSnapshotStalenessDays();
        if (SnapshotReminderDaysBox is not null)
        {
            SnapshotReminderDaysBox.Text = saved.ToString(CultureInfo.InvariantCulture);
        }
        ShowSavedBadge();
        SettingsChanged?.Invoke();
    }

    public void SetSteamGridDbApiKey(string? apiKey)
    {
        _registry.SetSteamGridDbApiKey(apiKey);
        string saved = _registry.GetSteamGridDbApiKey();
        if (SgdbApiKeyBox is not null)
        {
            SgdbApiKeyBox.Text = saved;
        }
        UpdateSgdbKeyStatus(!string.IsNullOrWhiteSpace(saved));
        ShowSavedBadge();
        SettingsChanged?.Invoke();
    }

    public void SelectSection(string sectionId)
    {
        string norm = (sectionId ?? "").Trim().ToLowerInvariant() switch
        {
            SectionLibrary => SectionLibrary,
            SectionScanning => SectionScanning,
            SectionSnapshots => SectionSnapshots,
            SectionBugReports => SectionBugReports,
            SectionGolemPlay => SectionGolemPlay,
            SectionAbout => SectionAbout,
            _ => SectionToolchain
        };

        SetActiveTocButton(norm);
        Control? target = norm switch
        {
            SectionLibrary => LibrarySection,
            SectionScanning => ScanningSection,
            SectionSnapshots => SnapshotsSection,
            SectionBugReports => BugReportsSection,
            SectionGolemPlay => GolemPlaySection,
            SectionAbout => AboutSection,
            _ => ToolchainSection
        };
        if (target is null || SettingsScrollViewer is null || SettingsContentStack is null) return;

        Point? pos = target.TranslatePoint(new Point(0, 0), SettingsContentStack);
        if (pos.HasValue)
        {
            _suppressScrollSpy = true;
            double maxOffsetY = Math.Max(0, SettingsScrollViewer.Extent.Height - SettingsScrollViewer.Viewport.Height);
            double targetY = Math.Clamp(pos.Value.Y - 6, 0, maxOffsetY);
            SettingsScrollViewer.Offset = new Vector(0, targetY);
            Dispatcher.UIThread.Post(() => _suppressScrollSpy = false, DispatcherPriority.Background);
        }
    }

    private void SetActiveTocButton(string sectionId)
    {
        _activeSectionId = sectionId;
        UpdateTocButtonState(TocToolchainBtn, TocToolchainIcon, sectionId == SectionToolchain);
        UpdateTocButtonState(TocLibraryBtn, TocLibraryIcon, sectionId == SectionLibrary);
        UpdateTocButtonState(TocScanningBtn, TocScanningIcon, sectionId == SectionScanning);
        UpdateTocButtonState(TocSnapshotsBtn, TocSnapshotsIcon, sectionId == SectionSnapshots);
        UpdateTocButtonState(TocBugReportsBtn, TocBugReportsIcon, sectionId == SectionBugReports);
        UpdateTocButtonState(TocGolemPlayBtn, TocGolemPlayIcon, sectionId == SectionGolemPlay);
        UpdateTocButtonState(TocAboutBtn, TocAboutIcon, sectionId == SectionAbout);
    }

    private static void UpdateTocButtonState(Button? btn, PathIcon? icon, bool active)
    {
        if (btn is not null)
        {
            btn.Classes.Set("active", active);
        }
        if (icon is not null)
        {
            icon.Foreground = active
                ? Brush.Parse("#3B82F6")
                : Brush.Parse("#71717A");
        }
    }

    private void OnTocSectionClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string sectionId })
        {
            SelectSection(sectionId);
        }
    }

    private void OnSettingsScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_suppressScrollSpy || SettingsScrollViewer is null || SettingsContentStack is null) return;

        double maxOffsetY = Math.Max(0, SettingsScrollViewer.Extent.Height - SettingsScrollViewer.Viewport.Height);
        if (maxOffsetY <= 1) return;

        double offsetY = SettingsScrollViewer.Offset.Y;
        if (offsetY >= maxOffsetY - 4)
        {
            SetActiveTocButton(SectionAbout);
            return;
        }

        double threshold = offsetY + 80;
        string current = SectionToolchain;
        foreach ((string id, Control? sec) in new (string, Control?)[]
                 {
                     (SectionToolchain, ToolchainSection),
                     (SectionLibrary, LibrarySection),
                     (SectionScanning, ScanningSection),
                     (SectionSnapshots, SnapshotsSection),
                     (SectionBugReports, BugReportsSection),
                     (SectionGolemPlay, GolemPlaySection),
                     (SectionAbout, AboutSection)
                 })
        {
            Point? pos = sec?.TranslatePoint(new Point(0, 0), SettingsContentStack);
            if (pos.HasValue && pos.Value.Y <= threshold)
            {
                current = id;
            }
        }
        SetActiveTocButton(current);
    }

    private void OnDownloadToolsAsNeededChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool enabled = DownloadToolsAsNeededCheckBox?.IsChecked == true;
        _registry.SetDownloadToolsAsNeeded(enabled);
        ShowSavedBadge();
        SettingsChanged?.Invoke();
    }

    private void OnRecursiveSearchToggleChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool enabled = RecursiveSearchToggle?.IsChecked == true;
        _registry.SetSearchFoldersRecursively(enabled);
        ShowSavedBadge();
        SettingsChanged?.Invoke();
    }

    private void OnSaveSnapshotReminderDaysClicked(object? sender, RoutedEventArgs e)
    {
        if (SnapshotReminderDaysBox is not null
            && int.TryParse(SnapshotReminderDaysBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int days)
            && days >= 1)
        {
            SetSnapshotReminderDays(days);
        }
        else if (SettingsSavedText is not null)
        {
            SettingsSavedText.Foreground = Brush.Parse("#F87171");
            SettingsSavedText.Text = "Enter 1–365 days";
            _savedClearTimer.Stop();
            _savedClearTimer.Start();
        }
    }

    private void OnOpenToolchainClicked(object? sender, RoutedEventArgs e)
        => OpenToolchainRequested?.Invoke();

    private void OnOpenSgdbKeyPageClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "https://www.steamgriddb.com/profile/preferences/api",
                UseShellExecute = true
            });
        }
        catch { }
    }

    private void OnToggleSgdbKeyVisibilityClicked(object? sender, RoutedEventArgs e)
    {
        _isKeyVisible = !_isKeyVisible;
        if (SgdbApiKeyBox is not null)
        {
            SgdbApiKeyBox.PasswordChar = _isKeyVisible ? '\0' : '•';
        }
        if (ToggleSgdbKeyVisibilityBtn is not null)
        {
            ToggleSgdbKeyVisibilityBtn.Content = _isKeyVisible ? "Hide" : "Show";
        }
    }

    private void OnSaveSgdbApiKeyClicked(object? sender, RoutedEventArgs e)
    {
        SetSteamGridDbApiKey(SgdbApiKeyBox?.Text);
    }

    private async void OnScrapeMissingClicked(object? sender, RoutedEventArgs e)
    {
        if (_scrapeCts is not null)
        {
            _scrapeCts.Cancel();
            if (ScrapeStatusText is not null)
            {
                ScrapeStatusText.Text = "Cancelling scrape…";
            }
            return;
        }

        if (ScrapeMissingRequested is null) return;

        _scrapeCts = new CancellationTokenSource();
        if (ScrapeMissingBtn is not null)
        {
            ScrapeMissingBtn.Content = "Cancel Scrape";
        }
        if (ScrapeProgressPanel is not null)
        {
            ScrapeProgressPanel.IsVisible = true;
        }
        if (ScrapeProgressBar is not null)
        {
            ScrapeProgressBar.IsIndeterminate = true;
            ScrapeProgressBar.Value = 0;
        }
        if (ScrapeStatusText is not null)
        {
            ScrapeStatusText.Foreground = Brush.Parse("#CBD5E1");
            ScrapeStatusText.Text = "Preparing metadata & SteamGridDB scrape…";
        }

        var progress = new Progress<GameScrapeProgress>(p =>
        {
            if (ScrapeProgressBar is not null)
            {
                ScrapeProgressBar.IsIndeterminate = false;
                ScrapeProgressBar.Maximum = Math.Max(1, p.TotalCount);
                ScrapeProgressBar.Value = p.CurrentIndex;
            }
            if (ScrapeStatusText is not null)
            {
                ScrapeStatusText.Text = p.Message;
            }
        });

        try
        {
            BulkScrapeSummary summary = await ScrapeMissingRequested(progress, _scrapeCts.Token);
            if (ScrapeProgressBar is not null)
            {
                ScrapeProgressBar.IsIndeterminate = false;
                ScrapeProgressBar.Maximum = 100;
                ScrapeProgressBar.Value = 100;
            }
            if (ScrapeStatusText is not null)
            {
                if (summary.Cancelled)
                {
                    ScrapeStatusText.Foreground = Brush.Parse("#FCD34D");
                    ScrapeStatusText.Text = $"Cancelled. Covers: {summary.CoversDownloaded}, Metadata: {summary.MetadataUpdated}.";
                }
                else if (summary.ErrorCount > 0 && summary.CoversDownloaded == 0 && summary.MetadataUpdated == 0)
                {
                    ScrapeStatusText.Foreground = Brush.Parse("#F87171");
                    ScrapeStatusText.Text = summary.FirstError ?? "Scrape failed.";
                }
                else
                {
                    ScrapeStatusText.Foreground = Brush.Parse("#6EE7B7");
                    string keyNote = summary.MissingApiKey ? " (Wikipedia metadata only — add a SteamGridDB API key for covers)" : "";
                    ScrapeStatusText.Text =
                        $"Done! {summary.CoversDownloaded} cover(s), {summary.HeroesDownloaded} hero(es), {summary.MetadataUpdated} metadata updated, {summary.SkippedCount} already complete.{keyNote}";
                }
            }
        }
        catch (Exception ex)
        {
            if (ScrapeStatusText is not null)
            {
                ScrapeStatusText.Foreground = Brush.Parse("#F87171");
                ScrapeStatusText.Text = ex.Message;
            }
        }
        finally
        {
            _scrapeCts?.Dispose();
            _scrapeCts = null;
            if (ScrapeMissingBtn is not null)
            {
                ScrapeMissingBtn.Content = "Scrape Missing Art & Metadata";
            }
        }
    }

    private void UpdateSgdbKeyStatus(bool configured)
    {
        if (SgdbKeyStatusText is null) return;
        SgdbKeyStatusText.Text = configured ? "Key configured ✓" : "Not configured";
        SgdbKeyStatusText.Foreground = Brush.Parse(configured ? "#6EE7B7" : "#64748B");
    }

    private void OnOpenWorkspaceFolderClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            string dir = _registry.GolemRoot;
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
            }
        }
        catch { }
    }

    public void RefreshGolemPlayPairingUi()
    {
        bool prevLoading = _loading;
        _loading = true;
        try
        {
            if (RequireConnectionPinToggle is not null)
            {
                RequireConnectionPinToggle.IsChecked = _registry.GetRequireConnectionPin();
            }
            if (BackupDeviceIpBox is not null)
            {
                BackupDeviceIpBox.Text = _registry.GetBackupDeviceIp();
            }
            var paired = _registry.GetPairedPlayDevices();
            if (PairedDevicesSummaryText is not null)
            {
                PairedDevicesSummaryText.Text = paired.Count == 0
                    ? "No linked devices yet."
                    : $"{paired.Count} linked: " + string.Join(", ", paired.Select(p =>
                    {
                        string ipPart = string.IsNullOrWhiteSpace(p.LastIp) ? "" : $" ({p.LastIp})";
                        string primaryPart = p.IsPrimary ? " ★ Primary" : "";
                        return $"{p.Alias}{primaryPart}{ipPart}";
                    }));
            }
            if (UnpairAllDevicesBtn is not null)
            {
                UnpairAllDevicesBtn.IsEnabled = paired.Count > 0;
            }
            if (SendAllSavesTargetCombo is not null)
            {
                string? prevPeerId = (SendAllSavesTargetCombo.SelectedItem as ComboBoxItem)?.Tag as string;
                List<HandheldSendTarget> targets = ResolveSendTargets?.Invoke() ?? [];
                SendAllSavesTargetCombo.Items.Clear();
                int selectedIdx = 0;
                for (int i = 0; i < targets.Count; i++)
                {
                    HandheldSendTarget t = targets[i];
                    string primaryTag = t.IsPrimary ? "★ " : "";
                    string label = t.IsOnline ? $"{primaryTag}{t.Alias} (Online)" : $"{primaryTag}{t.Alias} (Paired)";
                    SendAllSavesTargetCombo.Items.Add(new ComboBoxItem { Content = label, Tag = t.PeerId });
                    if (!string.IsNullOrWhiteSpace(prevPeerId) && string.Equals(t.PeerId, prevPeerId, StringComparison.OrdinalIgnoreCase))
                    {
                        selectedIdx = i;
                    }
                }
                if (targets.Count == 0)
                {
                    SendAllSavesTargetCombo.Items.Add(new ComboBoxItem { Content = "No linked device", Tag = "" });
                    SendAllSavesTargetCombo.SelectedIndex = 0;
                    SendAllSavesTargetCombo.IsEnabled = false;
                }
                else
                {
                    SendAllSavesTargetCombo.SelectedIndex = selectedIdx;
                    SendAllSavesTargetCombo.IsEnabled = true;
                }
            }
        }
        finally
        {
            _loading = prevLoading;
        }
    }

    private async void OnSendAllSavesClicked(object? sender, RoutedEventArgs e)
    {
        if (_sendAllSavesCts is not null)
        {
            _sendAllSavesCts.Cancel();
            if (SendAllSavesStatusText is not null)
            {
                SendAllSavesStatusText.Text = "Cancelling save transfer…";
            }
            return;
        }

        if (SendAllSavesRequested is null) return;

        string? selectedPeerId = (SendAllSavesTargetCombo?.SelectedItem as ComboBoxItem)?.Tag as string;
        if (string.IsNullOrWhiteSpace(selectedPeerId) && (ResolveSendTargets?.Invoke().Count ?? 0) == 0)
        {
            if (SendAllSavesProgressPanel is not null) SendAllSavesProgressPanel.IsVisible = true;
            if (SendAllSavesProgressBar is not null)
            {
                SendAllSavesProgressBar.IsIndeterminate = false;
                SendAllSavesProgressBar.Maximum = 100;
                SendAllSavesProgressBar.Value = 0;
            }
            if (SendAllSavesStatusText is not null)
            {
                SendAllSavesStatusText.Foreground = Brush.Parse("#F87171");
                SendAllSavesStatusText.Text = "Link a handheld first in the Handheld tab.";
            }
            return;
        }

        _sendAllSavesCts = new CancellationTokenSource();
        if (SendAllSavesBtn is not null)
        {
            SendAllSavesBtn.Content = "Cancel Send";
        }
        if (SendAllSavesTargetCombo is not null)
        {
            SendAllSavesTargetCombo.IsEnabled = false;
        }
        if (SendAllSavesProgressPanel is not null)
        {
            SendAllSavesProgressPanel.IsVisible = true;
        }
        if (SendAllSavesProgressBar is not null)
        {
            SendAllSavesProgressBar.IsIndeterminate = true;
            SendAllSavesProgressBar.Value = 0;
        }
        if (SendAllSavesStatusText is not null)
        {
            SendAllSavesStatusText.Foreground = Brush.Parse("#CBD5E1");
            SendAllSavesStatusText.Text = "Preparing save files…";
        }

        var progress = new Progress<(int Current, int Total, string Message)>(p =>
        {
            if (SendAllSavesProgressBar is not null)
            {
                SendAllSavesProgressBar.IsIndeterminate = false;
                SendAllSavesProgressBar.Maximum = Math.Max(1, p.Total);
                SendAllSavesProgressBar.Value = p.Current;
            }
            if (SendAllSavesStatusText is not null)
            {
                SendAllSavesStatusText.Text = p.Message;
            }
        });

        try
        {
            BulkSaveSendSummary summary = await SendAllSavesRequested(selectedPeerId, progress, _sendAllSavesCts.Token);
            if (SendAllSavesProgressBar is not null)
            {
                SendAllSavesProgressBar.IsIndeterminate = false;
                SendAllSavesProgressBar.Maximum = 100;
                SendAllSavesProgressBar.Value = 100;
            }
            if (SendAllSavesStatusText is not null)
            {
                if (summary.Results.Count == 0 && summary.FailedCount == 0)
                {
                    SendAllSavesStatusText.Foreground = Brush.Parse("#94A3B8");
                    SendAllSavesStatusText.Text = $"No PC save files found to send to {summary.TargetAlias} ({summary.SkippedEmptyCount} port(s) empty).";
                }
                else
                {
                    bool allFailed = summary.FailedCount > 0 && summary.SentCount == 0 && summary.IdenticalCount == 0 && summary.ConflictCount == 0;
                    SendAllSavesStatusText.Foreground = Brush.Parse(allFailed
                        ? "#F87171"
                        : (summary.ConflictCount > 0 || summary.FailedCount > 0 ? "#FCD34D" : "#6EE7B7"));
                    string errNote = !string.IsNullOrWhiteSpace(summary.FirstError) ? $" ({summary.FirstError})" : "";
                    SendAllSavesStatusText.Text =
                        $"Done! Sent {summary.SentCount}, up to date {summary.IdenticalCount}, conflict-staged {summary.ConflictCount}, skipped empty {summary.SkippedEmptyCount}, failed {summary.FailedCount} -> {summary.TargetAlias}{errNote}";
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (SendAllSavesStatusText is not null)
            {
                SendAllSavesStatusText.Foreground = Brush.Parse("#FCD34D");
                SendAllSavesStatusText.Text = "Cancelled bulk save transfer.";
            }
        }
        catch (Exception ex)
        {
            if (SendAllSavesStatusText is not null)
            {
                SendAllSavesStatusText.Foreground = Brush.Parse("#F87171");
                SendAllSavesStatusText.Text = ex.Message;
            }
        }
        finally
        {
            _sendAllSavesCts?.Dispose();
            _sendAllSavesCts = null;
            if (SendAllSavesBtn is not null)
            {
                SendAllSavesBtn.Content = "Send All Save Files";
            }
            RefreshGolemPlayPairingUi();
        }
    }

    private void OnRequireConnectionPinChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool enabled = RequireConnectionPinToggle?.IsChecked == true;
        _registry.SetRequireConnectionPin(enabled);
        ShowSavedBadge();
        SettingsChanged?.Invoke();
    }

    private void OnUnpairAllPlayDevicesClicked(object? sender, RoutedEventArgs e)
    {
        _registry.ClearPairedPlayDevices();
        RefreshGolemPlayPairingUi();
        ShowSavedBadge();
        SettingsChanged?.Invoke();
    }

    private void OnSaveBackupDeviceIpClicked(object? sender, RoutedEventArgs e)
    {
        _registry.SetBackupDeviceIp(BackupDeviceIpBox?.Text);
        if (BackupDeviceIpBox is not null)
        {
            BackupDeviceIpBox.Text = _registry.GetBackupDeviceIp();
        }
        ShowSavedBadge();
        SettingsChanged?.Invoke();
    }

    public void RefreshBugArchiveUi()
    {
        (long totalBytes, int count) = ResolveBugArchiveStats?.Invoke() ?? (0L, 0);
        if (BugArchiveSizeText is not null)
        {
            BugArchiveSizeText.Text = $"{PortBugReportService.FormatBytes(totalBytes)} ({count} archived)";
        }
        if (ClearBugArchiveBtn is not null)
        {
            ClearBugArchiveBtn.IsEnabled = count > 0 || totalBytes > 0;
        }
    }

    private void OnClearBugArchiveClicked(object? sender, RoutedEventArgs e)
    {
        (int cleared, long freedBytes, int failed) = ClearBugArchiveRequested?.Invoke() ?? (0, 0L, 0);
        RefreshBugArchiveUi();
        if (SettingsSavedText is not null)
        {
            if (failed > 0)
            {
                SettingsSavedText.Foreground = Brush.Parse("#F87171");
                SettingsSavedText.Text = $"Could not clear {failed} archived report(s)";
            }
            else if (cleared > 0 || freedBytes > 0)
            {
                SettingsSavedText.Foreground = Brush.Parse("#6EE7B7");
                SettingsSavedText.Text = $"Cleared archive ({PortBugReportService.FormatBytes(freedBytes)})";
            }
            else
            {
                SettingsSavedText.Foreground = Brush.Parse("#94A3B8");
                SettingsSavedText.Text = "Archive empty";
            }
            _savedClearTimer.Stop();
            _savedClearTimer.Start();
        }
        SettingsChanged?.Invoke();
    }

    private void ShowSavedBadge()
    {
        if (SettingsSavedText is null) return;
        SettingsSavedText.Foreground = Brush.Parse("#6EE7B7");
        SettingsSavedText.Text = "Saved";
        _savedClearTimer.Stop();
        _savedClearTimer.Start();
    }
}
