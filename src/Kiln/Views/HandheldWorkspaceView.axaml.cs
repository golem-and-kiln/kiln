using System.Diagnostics;
using System.Net;
using System.Text;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DecompObserver.Models;
using DecompObserver.Services;
using Golem.Sync;
using IOPath = System.IO.Path;

namespace DecompObserver.Views;

public partial class HandheldWorkspaceView : UserControl
{
    private const double CoverWidth = 170;
    private const double CoverHeight = 255;
    private const double CardWidth = CoverWidth + 2;
    private const double CardHeight = CoverHeight + 2;

    private static readonly Geometry GamepadEmblemGeometry = Geometry.Parse(
        "M21 6H3c-1.1 0-2 .9-2 2v8c0 1.1.9 2 2 2h18c1.1 0 2-.9 2-2V8c0-1.1-.9-2-2-2zm-10 7H8v3H6v-3H3v-2h3V8h2v3h3v2zm4.5 2c-.83 0-1.5-.67-1.5-1.5s.67-1.5 1.5-1.5 1.5.67 1.5 1.5-.67 1.5-1.5 1.5zm4-3c-.83 0-1.5-.67-1.5-1.5S18.67 9 19.5 9s1.5.67 1.5 1.5-.67 1.5-1.5 1.5z");

    private sealed record HandheldDeviceItem(
        string PeerId,
        string Alias,
        PairedPeerRecord? Paired,
        PeerAnnouncement? LivePeer,
        bool IsWired,
        bool IsEphemeralWired,
        bool IsPrimary);

    private readonly StringBuilder _logSb = new();
    private readonly Dictionary<string, List<InstalledGameState>> _remoteGamesByPeer = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _remoteGamesErrorByPeer = new(StringComparer.OrdinalIgnoreCase);
    private WorkspaceRegistryService? _registry;
    private GolemBuildSyncService? _syncService;
    private List<ResolvedProjectRecord> _projects = [];
    private List<PairedPeerRecord> _linkedDevices = [];
    private List<PeerAnnouncement> _wiredPeers = [];
    private string? _activeDetailPeerId;
    private string? _highlightedGameTitle;
    private bool _loadingRemoteGames;
    private bool _linkingDevice;
    private bool _formattingPin;
    private bool _busy;

    public event Action? ProjectsRefreshRequested;
    public event Action? DetailViewStateChanged;

    public bool IsDeviceDetailOpen => !string.IsNullOrWhiteSpace(_activeDetailPeerId);
    public bool IsAddDeviceModalVisible => LinkDeviceModalOverlay?.IsVisible == true;
    public int PresyncedDeviceCardCount => _linkedDevices.Count;
    public int TotalVisibleDeviceCardCount => BuildDeviceDisplayList().Count;

    public HandheldWorkspaceView()
    {
        InitializeComponent();
    }

    public void Bind(
        WorkspaceRegistryService registry,
        GolemBuildSyncService? syncService,
        List<ResolvedProjectRecord> projects,
        string? highlightGameTitle = null)
    {
        bool firstBind = _syncService is null && syncService is not null;
        _registry = registry;
        _syncService = syncService;
        _projects = projects.ToList();
        if (!string.IsNullOrWhiteSpace(highlightGameTitle))
        {
            _highlightedGameTitle = highlightGameTitle;
        }

        if (firstBind && _syncService is not null)
        {
            _syncService.PeersChanged += () => Dispatcher.UIThread.Post(RefreshLinkedDevicesUi);
            _syncService.PairingChanged += () => Dispatcher.UIThread.Post(() =>
            {
                RefreshLinkedDevicesUi();
                if (IsDeviceDetailOpen)
                {
                    _ = FetchSelectedDeviceGamesAsync();
                }
            });
            _syncService.DeviceGamesChanged += _gameId => Dispatcher.UIThread.Post(() =>
            {
                if (IsDeviceDetailOpen)
                {
                    _ = FetchSelectedDeviceGamesAsync();
                }
            });
            _syncService.ActivityLog += msg => Dispatcher.UIThread.Post(() => AppendLog(msg));
            _syncService.SaveSynced += resp => Dispatcher.UIThread.Post(() =>
            {
                StatusText.Text = resp.Message;
                RefreshConflictsUi();
            });
        }

        _linkedDevices = _registry?.GetPairedPlayDevices().ToList() ?? [];
        _wiredPeers = _syncService?.GetDirectWiredPlayPeers().ToList() ?? [];
        List<HandheldDeviceItem> visibleItems = BuildDeviceDisplayList();
        if (!string.IsNullOrWhiteSpace(highlightGameTitle) && visibleItems.Count > 0 && !IsDeviceDetailOpen)
        {
            _activeDetailPeerId = visibleItems[0].PeerId;
            DetailViewStateChanged?.Invoke();
        }

        RefreshLinkedDevicesUi();
        if (IsDeviceDetailOpen)
        {
            _ = FetchSelectedDeviceGamesAsync();
        }
    }

    public void OpenDeviceDetail(string peerId)
    {
        if (string.IsNullOrWhiteSpace(peerId)) return;
        HandheldDeviceItem? match = BuildDeviceDisplayList().FirstOrDefault(d =>
            string.Equals(d.PeerId, peerId, StringComparison.OrdinalIgnoreCase));
        if (match is null) return;

        bool changed = !string.Equals(_activeDetailPeerId, match.PeerId, StringComparison.OrdinalIgnoreCase);
        _activeDetailPeerId = match.PeerId;
        RefreshLinkedDevicesUi();
        if (changed)
        {
            DetailViewStateChanged?.Invoke();
        }
        _ = FetchSelectedDeviceGamesAsync();
    }

    public void CloseDeviceDetail()
    {
        if (_activeDetailPeerId is null) return;
        _activeDetailPeerId = null;
        RefreshLinkedDevicesUi();
        DetailViewStateChanged?.Invoke();
    }

    public void OpenAddDeviceModal()
    {
        LinkDeviceNameBox.Text = "";
        LinkDevicePinBox.Text = "";
        LinkDeviceStatusText.IsVisible = false;
        LinkDeviceStatusText.Text = "";
        LinkDeviceModalOverlay.IsVisible = true;
        Dispatcher.UIThread.Post(() => LinkDevicePinBox.Focus());
    }

    public void CloseAddDeviceModal()
    {
        LinkDeviceModalOverlay.IsVisible = false;
    }

    private List<HandheldDeviceItem> BuildDeviceDisplayList()
    {
        var items = new List<HandheldDeviceItem>();
        var seenPeerIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (PeerAnnouncement wired in _wiredPeers)
        {
            if (string.IsNullOrWhiteSpace(wired.PeerId) || !seenPeerIds.Add(wired.PeerId)) continue;
            PairedPeerRecord? paired = _linkedDevices.FirstOrDefault(d =>
                string.Equals(d.PeerId, wired.PeerId, StringComparison.OrdinalIgnoreCase));
            string alias = paired is not null && !string.IsNullOrWhiteSpace(paired.Alias)
                ? paired.Alias
                : (string.IsNullOrWhiteSpace(wired.Alias) ? "Handheld (Wired)" : wired.Alias.Trim());
            items.Add(new HandheldDeviceItem(
                wired.PeerId,
                alias,
                paired,
                wired,
                IsWired: true,
                IsEphemeralWired: paired is null,
                IsPrimary: paired?.IsPrimary == true));
        }

        foreach (PairedPeerRecord dev in _linkedDevices)
        {
            if (string.IsNullOrWhiteSpace(dev.PeerId) || !seenPeerIds.Add(dev.PeerId)) continue;
            PeerAnnouncement? live = FindLivePeer(dev);
            items.Add(new HandheldDeviceItem(
                dev.PeerId,
                dev.Alias,
                dev,
                live,
                IsWired: live?.IsDirectWired == true,
                IsEphemeralWired: false,
                IsPrimary: dev.IsPrimary));
        }

        return items;
    }

    private HandheldDeviceItem? GetSelectedDeviceItem()
    {
        if (string.IsNullOrWhiteSpace(_activeDetailPeerId)) return null;
        return BuildDeviceDisplayList().FirstOrDefault(d =>
            string.Equals(d.PeerId, _activeDetailPeerId, StringComparison.OrdinalIgnoreCase));
    }

    private PeerAnnouncement? FindLivePeer(PairedPeerRecord dev)
    {
        if (_syncService is null) return null;
        return _syncService.GetPlayPeers().FirstOrDefault(p =>
            string.Equals(p.PeerId, dev.PeerId, StringComparison.OrdinalIgnoreCase));
    }

    private void RefreshLinkedDevicesUi()
    {
        _linkedDevices = _registry?.GetPairedPlayDevices().ToList() ?? [];
        _wiredPeers = _syncService?.GetDirectWiredPlayPeers().ToList() ?? [];

        List<HandheldDeviceItem> allDevices = BuildDeviceDisplayList();

        bool detailCleared = false;
        if (!string.IsNullOrWhiteSpace(_activeDetailPeerId)
            && !allDevices.Any(d => string.Equals(d.PeerId, _activeDetailPeerId, StringComparison.OrdinalIgnoreCase)))
        {
            _activeDetailPeerId = null;
            detailCleared = true;
        }

        bool showDetail = IsDeviceDetailOpen;
        DevicesHubGrid.IsVisible = !showDetail;
        DeviceDetailGrid.IsVisible = showDetail;

        RenderDeviceCards(allDevices);

        if (showDetail)
        {
            HandheldDeviceItem? active = GetSelectedDeviceItem();
            if (active is not null)
            {
                UpdateDeviceDetailHeader(active);
                RenderGamesList();
                RefreshConflictsUi();
            }
        }

        if (detailCleared)
        {
            DetailViewStateChanged?.Invoke();
        }
    }

    private void UpdateDeviceDetailHeader(HandheldDeviceItem active)
    {
        DetailDeviceNameText.Text = active.Alias;
        UnlinkDeviceBtn.IsVisible = !active.IsEphemeralWired;
        DetailDevicePrimaryPill.IsVisible = active.IsPrimary;

        if (MarkPrimaryDeviceBtn is not null)
        {
            MarkPrimaryDeviceBtn.IsVisible = active.Paired is not null;
            if (active.IsPrimary)
            {
                MarkPrimaryDeviceBtn.Content = "★ Primary Device";
                MarkPrimaryDeviceBtn.Background = Brush.Parse("#854D0E");
                MarkPrimaryDeviceBtn.BorderBrush = Brush.Parse("#FACC15");
                MarkPrimaryDeviceBtn.Foreground = Brush.Parse("#FEF9C3");
                ToolTip.SetTip(MarkPrimaryDeviceBtn, "Saves auto-sync with this Primary device. Click to unmark Primary.");
            }
            else
            {
                MarkPrimaryDeviceBtn.Content = "☆ Mark as Primary";
                MarkPrimaryDeviceBtn.Background = Brush.Parse("#1A1F2E");
                MarkPrimaryDeviceBtn.BorderBrush = Brush.Parse("#CA8A04");
                MarkPrimaryDeviceBtn.Foreground = Brush.Parse("#FDE047");
                ToolTip.SetTip(MarkPrimaryDeviceBtn, "Mark as your Primary device so saves auto-sync seamlessly (other devices only receive builds/catalog).");
            }
        }

        PeerAnnouncement? live = active.LivePeer;
        bool isOnline = live is not null;

        if (active.IsWired && isOnline)
        {
            DetailDeviceStatusPill.Background = Brush.Parse("#0E4F5C");
            DetailDeviceStatusPill.BorderBrush = Brush.Parse("#22D3EE");
            DetailDeviceStatusText.Foreground = Brush.Parse("#A5F3FC");
            DetailDeviceStatusText.Text = "WIRED";
        }
        else if (isOnline)
        {
            DetailDeviceStatusPill.Background = Brush.Parse("#064E3B");
            DetailDeviceStatusPill.BorderBrush = Brush.Parse("#10B981");
            DetailDeviceStatusText.Foreground = Brush.Parse("#6EE7B7");
            DetailDeviceStatusText.Text = "ONLINE";
        }
        else
        {
            DetailDeviceStatusPill.Background = Brush.Parse("#1E293B");
            DetailDeviceStatusPill.BorderBrush = Brush.Parse("#475569");
            DetailDeviceStatusText.Foreground = Brush.Parse("#CBD5E1");
            DetailDeviceStatusText.Text = "OFFLINE";
        }

        string deviceInfo = live is not null
            ? $"{live.HostIp}:{live.HttpPort}"
                + (live.FreeSpaceBytes > 0 ? $" · {SyncPathHelper.FormatBytes(live.FreeSpaceBytes)} free" : "")
                + (live.DeveloperMode ? " · DEV" : "")
            : (active.Paired is not null && !string.IsNullOrWhiteSpace(active.Paired.LastIp)
                ? $"Last seen {active.Paired.LastIp}:{(active.Paired.LastPort > 0 ? active.Paired.LastPort : GolemSyncDefaults.DefaultPlayPort)}"
                : "Offline on LAN");

        string receiverIp = live is not null
            ? LanDiscoveryService.GetLocalIpForPeer(live.HostIp)
            : LanDiscoveryService.GetPrimaryLocalIp();
        string receiverInfo = _syncService is null
            ? "PC Receiver: disabled in headless mode"
            : (_syncService.IsServerRunning
                ? $"PC Receiver: {receiverIp}:{_syncService.ListenPort}"
                : $"PC Receiver error: {_syncService.ServerError ?? "not started"}");

        DetailDeviceMetaText.Text = $"{deviceInfo}   ·   {receiverInfo}";
    }

    private void RenderDeviceCards(List<HandheldDeviceItem>? prebuilt = null)
    {
        if (DeviceCardsWrapPanel is null) return;
        DeviceCardsWrapPanel.Children.Clear();

        List<HandheldDeviceItem> ordered = (prebuilt ?? BuildDeviceDisplayList())
            .OrderByDescending(d => d.IsPrimary)
            .ThenByDescending(d => d.IsWired)
            .ThenByDescending(d => d.LivePeer is not null)
            .ThenBy(d => d.Alias, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (HandheldDeviceItem dev in ordered)
        {
            DeviceCardsWrapPanel.Children.Add(BuildDeviceCard(dev));
        }

        DeviceCardsWrapPanel.Children.Add(BuildAddNewDeviceCard());
    }

    private Control BuildDeviceCard(HandheldDeviceItem dev)
    {
        PeerAnnouncement? live = dev.LivePeer;
        bool isOnline = live is not null;
        bool isWired = dev.IsWired && isOnline;
        Color accentColor = Color.Parse(isWired ? "#22D3EE" : (isOnline ? "#10B981" : "#38BDF8"));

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

        string endpointText = live is not null
            ? $"{live.HostIp}:{live.HttpPort}"
            : (dev.Paired is not null && !string.IsNullOrWhiteSpace(dev.Paired.LastIp)
                ? $"{dev.Paired.LastIp}:{(dev.Paired.LastPort > 0 ? dev.Paired.LastPort : GolemSyncDefaults.DefaultPlayPort)}"
                : "LAN");

        var coverContainer = new Grid
        {
            Width = CoverWidth,
            Height = CoverHeight,
            ClipToBounds = true,
            Background = grad
        };

        coverContainer.Children.Add(new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(14, 24, 14, 14),
            Spacing = 12,
            Children =
            {
                new Border
                {
                    Width = 60,
                    Height = 60,
                    CornerRadius = new CornerRadius(14),
                    Background = new SolidColorBrush(Color.FromArgb(40, accentColor.R, accentColor.G, accentColor.B)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(120, accentColor.R, accentColor.G, accentColor.B)),
                    BorderThickness = new Thickness(1),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Child = new PathIcon
                    {
                        Width = 30,
                        Height = 30,
                        Foreground = Brush.Parse(isWired ? "#67E8F9" : (isOnline ? "#6EE7B7" : "#93C5FD")),
                        Data = GamepadEmblemGeometry
                    }
                },
                new TextBlock
                {
                    Text = dev.Alias,
                    FontSize = 15,
                    FontWeight = FontWeight.Bold,
                    Foreground = Brush.Parse("#F8FAFC"),
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    MaxLines = 3,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    LineHeight = 19,
                    HorizontalAlignment = HorizontalAlignment.Center
                }
            }
        });

        string pillBg = isWired ? "#CC0E4F5C" : (isOnline ? "#CC064E3B" : "#CC1E293B");
        string pillBorder = isWired ? "#22D3EE" : (isOnline ? "#10B981" : "#475569");
        string pillFg = isWired ? "#A5F3FC" : (isOnline ? "#A7F3D0" : "#CBD5E1");
        string pillText = isWired ? "WIRED" : (isOnline ? "ONLINE" : "OFFLINE");

        coverContainer.Children.Add(new Border
        {
            Background = Brush.Parse(pillBg),
            BorderBrush = Brush.Parse(pillBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 2),
            Margin = new Thickness(0, 8, 8, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock
            {
                Text = pillText,
                FontSize = 8.5,
                FontWeight = FontWeight.ExtraBold,
                Foreground = Brush.Parse(pillFg)
            }
        });

        if (dev.IsPrimary)
        {
            coverContainer.Children.Add(new Border
            {
                Background = Brush.Parse("#CC422006"),
                BorderBrush = Brush.Parse("#FACC15"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 2),
                Margin = new Thickness(8, 8, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock
                {
                    Text = "★ PRIMARY",
                    FontSize = 8.5,
                    FontWeight = FontWeight.ExtraBold,
                    Foreground = Brush.Parse("#FEF08A")
                }
            });
        }

        string gamesLabel = _remoteGamesByPeer.TryGetValue(dev.PeerId, out List<InstalledGameState>? cachedGames)
            ? $"{cachedGames.Count} game{(cachedGames.Count == 1 ? "" : "s")}"
            : "";

        var surface = new Border
        {
            Classes = { "gameCoverSurface" },
            Margin = new Thickness(1),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(9),
            ClipToBounds = true,
            Child = coverContainer
        };

        var frame = new Border
        {
            Classes = { "gameCoverFrame" },
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            IsHitTestVisible = false
        };

        var menu = new ContextMenu();
        var openItem = new MenuItem { Header = "Open Device" };
        openItem.Click += (_, _) => OpenDeviceDetail(dev.PeerId);
        menu.Items.Add(openItem);

        var refreshItem = new MenuItem { Header = "Refresh Games" };
        refreshItem.Click += (_, _) => OpenDeviceDetail(dev.PeerId);
        menu.Items.Add(refreshItem);

        if (dev.Paired is not null)
        {
            menu.Items.Add(new Separator());
            var primaryItem = new MenuItem
            {
                Header = dev.IsPrimary ? "☆ Unmark Primary" : "★ Mark as Primary"
            };
            primaryItem.Click += (_, _) =>
            {
                _syncService?.SetPrimaryPlayDevice(dev.IsPrimary ? null : dev.PeerId);
                RefreshLinkedDevicesUi();
            };
            menu.Items.Add(primaryItem);
            menu.Items.Add(new Separator());
            var unlinkItem = new MenuItem { Header = "Unlink Device" };
            unlinkItem.Click += (_, _) => UnlinkDevice(dev.Paired);
            menu.Items.Add(unlinkItem);
        }

        var btn = new Button
        {
            Classes = { "gameCoverCardBtn" },
            Width = CardWidth,
            Height = CardHeight,
            Margin = new Thickness(0, 0, 14, 16),
            Content = new Panel { Children = { surface, frame } },
            ContextMenu = menu
        };
        string tipState = isWired ? "Wired Direct Link" : (isOnline ? "Online" : "Offline");
        string tipPrimary = dev.IsPrimary ? "\n★ Primary Device (auto-syncs saves)" : "";
        string tipExtra = !string.IsNullOrEmpty(gamesLabel) ? $" · {gamesLabel}" : "";
        ToolTip.SetTip(btn, $"{dev.Alias}\n{tipState} ({endpointText}){tipExtra}{tipPrimary}\nClick to view installed games & sync saves.");
        btn.Click += (_, _) => OpenDeviceDetail(dev.PeerId);
        return btn;
    }

    private Control BuildAddNewDeviceCard()
    {
        var plusCircle = new Border
        {
            Width = 54,
            Height = 54,
            CornerRadius = new CornerRadius(27),
            Background = Brush.Parse("#141B2D"),
            BorderBrush = Brush.Parse("#2E4470"),
            BorderThickness = new Thickness(1.2),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new TextBlock
            {
                Text = "+",
                FontSize = 26,
                FontWeight = FontWeight.Light,
                Foreground = Brush.Parse("#60A5FA"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, -2, 0, 0)
            }
        };

        var centerContent = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Spacing = 12,
            Margin = new Thickness(16),
            Children =
            {
                plusCircle,
                new TextBlock
                {
                    Text = "Add New Device",
                    FontSize = 13,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = Brush.Parse("#E2E8F0"),
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap
                },
                new TextBlock
                {
                    Text = "Pair with Golem Play PIN",
                    FontSize = 10.5,
                    Foreground = Brush.Parse("#64748B"),
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap
                }
            }
        };

        var surface = new Border
        {
            Classes = { "addDeviceSurface" },
            CornerRadius = new CornerRadius(10),
            Margin = new Thickness(1),
            ClipToBounds = true,
            Child = centerContent
        };

        var dashedOutline = new Rectangle
        {
            Classes = { "addDeviceDashedBorder" },
            RadiusX = 10,
            RadiusY = 10,
            StrokeThickness = 1.75,
            StrokeDashArray = new AvaloniaList<double> { 3, 3 },
            Fill = Brushes.Transparent,
            IsHitTestVisible = false
        };

        var layeredCard = new Grid
        {
            Width = CardWidth,
            Height = CardHeight,
            Children = { surface, dashedOutline }
        };

        var btn = new Button
        {
            Classes = { "addDeviceCardBtn" },
            Width = CardWidth,
            Height = CardHeight,
            Margin = new Thickness(0, 0, 14, 16),
            Content = layeredCard
        };
        ToolTip.SetTip(btn, "Add a new Golem Play device using its 6-digit PIN");
        btn.Click += (_, _) => OpenAddDeviceModal();
        return btn;
    }

    private (string Host, int Port, string? AuthToken, string PeerId, string Alias)? ResolveTarget()
    {
        HandheldDeviceItem? dev = GetSelectedDeviceItem();
        if (dev is null) return null;

        PeerAnnouncement? live = dev.LivePeer;
        string host = !string.IsNullOrWhiteSpace(live?.HostIp) ? live!.HostIp : (dev.Paired?.LastIp ?? "");
        int port = live is { HttpPort: > 0 }
            ? live.HttpPort
            : (dev.Paired is { LastPort: > 0 } ? dev.Paired.LastPort : GolemSyncDefaults.DefaultPlayPort);

        if (string.IsNullOrWhiteSpace(host)) return null;
        return (host.Trim(), port, dev.Paired?.AuthToken, dev.PeerId, dev.Alias);
    }

    private async Task FetchSelectedDeviceGamesAsync()
    {
        if (_syncService is null) return;
        HandheldDeviceItem? dev = GetSelectedDeviceItem();
        if (dev is null) return;

        var target = ResolveTarget();
        string peerId = dev.PeerId;

        if (target is null)
        {
            _remoteGamesErrorByPeer[peerId] = $"Device '{dev.Alias}' has no reachable IP yet.";
            RenderGamesList();
            return;
        }

        _loadingRemoteGames = true;
        if (!_remoteGamesByPeer.ContainsKey(peerId))
        {
            RenderGamesList();
        }

        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            List<InstalledGameState> remoteGames = await _syncService.Client.GetRemoteGamesAsync(
                target.Value.Host,
                target.Value.Port,
                timeoutCts.Token,
                target.Value.AuthToken);

            _remoteGamesByPeer[peerId] = remoteGames;
            _remoteGamesErrorByPeer[peerId] = null;

            if (!string.Equals(_activeDetailPeerId, peerId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            StatusText.Text = $"Synced {remoteGames.Count} installed game(s) from {dev.Alias}.";
        }
        catch (Exception ex)
        {
            _remoteGamesErrorByPeer[peerId] = ex.Message;
        }
        finally
        {
            _loadingRemoteGames = false;
            RenderDeviceCards();
            if (IsDeviceDetailOpen)
            {
                RenderGamesList();
                RefreshConflictsUi();
            }
        }
    }

    private void OnBackToDevicesClicked(object? sender, RoutedEventArgs e)
        => CloseDeviceDetail();

    private ResolvedProjectRecord? FindMatchingLocalProject(InstalledGameState remoteGame)
    {
        ResolvedProjectRecord? matched = _syncService?.FindProjectByIdOrTitle(remoteGame.GameId, remoteGame.GameTitle);
        if (matched is not null) return matched;

        return _projects.FirstOrDefault(p =>
            string.Equals(SyncPathHelper.SlugifyGameId(p.Snapshot.Title), remoteGame.GameId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.Snapshot.Title, remoteGame.GameTitle, StringComparison.OrdinalIgnoreCase));
    }

    private void RenderGamesList()
    {
        GamesStack.Children.Clear();

        HandheldDeviceItem? dev = GetSelectedDeviceItem();
        if (dev is null) return;

        _remoteGamesByPeer.TryGetValue(dev.PeerId, out List<InstalledGameState>? installed);
        _remoteGamesErrorByPeer.TryGetValue(dev.PeerId, out string? fetchErr);

        if (installed is null)
        {
            string msg = _loadingRemoteGames
                ? $"Querying {dev.Alias} for installed games..."
                : (!string.IsNullOrWhiteSpace(fetchErr)
                    ? $"{dev.Alias} is currently unreachable on LAN ({fetchErr}). Open Golem Play on the handheld and click Refresh."
                    : $"Waiting for {dev.Alias} to report its installed games...");
            GamesStack.Children.Add(new TextBlock
            {
                Text = msg,
                Foreground = Brush.Parse("#94A3B8"),
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(4)
            });
            return;
        }

        if (installed.Count == 0)
        {
            GamesStack.Children.Add(new TextBlock
            {
                Text = $"No games installed on {dev.Alias} yet. Install games from Downloads on Golem Play — only what is installed on {dev.Alias} will appear here.",
                Foreground = Brush.Parse("#94A3B8"),
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(4)
            });
            return;
        }

        var filtered = installed
            .OrderByDescending(g => !string.IsNullOrWhiteSpace(_highlightedGameTitle)
                && string.Equals(g.GameTitle, _highlightedGameTitle, StringComparison.OrdinalIgnoreCase))
            .ThenBy(g => g.GameTitle, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (InstalledGameState remoteGame in filtered)
        {
            ResolvedProjectRecord? proj = FindMatchingLocalProject(remoteGame);
            UnifiedGameEntry? unified = proj is not null && _syncService is not null
                ? _syncService.FindUnifiedByIdOrTitle(remoteGame.GameId, proj.Snapshot.Title)
                : null;
            PortTargetDiscovery targets = proj is not null
                ? GolemBuildSyncService.DiscoverEffectivePortTargets(proj, unified, proj.Snapshot.PcPortDir, proj.Snapshot.PlatformId)
                : new PortTargetDiscovery();

            bool highlighted = !string.IsNullOrWhiteSpace(_highlightedGameTitle)
                && string.Equals(remoteGame.GameTitle, _highlightedGameTitle, StringComparison.OrdinalIgnoreCase);

            var card = new Border
            {
                Background = Brush.Parse(highlighted ? "#192033" : "#171A24"),
                BorderBrush = Brush.Parse(highlighted ? "#3B82F6" : targets.HasAnyBinary ? "#2A3347" : "#232632"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 11)
            };

            var cardStack = new StackPanel { Spacing = 8 };

            var topRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            var leftTitle = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(0, 0, 12, 0) };

            string platRaw = !string.IsNullOrWhiteSpace(remoteGame.Platform) ? remoteGame.Platform : (proj?.Snapshot.PlatformId ?? "PC");
            string platUpper = platRaw.ToUpperInvariant();
            string platBg = platUpper == "N64" ? "#7F1D1D" : platUpper == "PS2" ? "#1E3A8A" : platUpper == "PC" ? "#14532D" : "#312E81";
            string platFg = platUpper == "N64" ? "#FCA5A5" : platUpper == "PS2" ? "#DBEAFE" : platUpper == "PC" ? "#BBF7D0" : "#C7D2FE";

            var platBadge = new Border
            {
                Background = Brush.Parse(platBg),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(7, 2),
                Margin = new Thickness(0, 0, 9, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = platUpper,
                    FontSize = 10,
                    FontWeight = FontWeight.ExtraBold,
                    Foreground = Brush.Parse(platFg)
                }
            };
            Grid.SetColumn(platBadge, 0);
            leftTitle.Children.Add(platBadge);

            string displayTitle = !string.IsNullOrWhiteSpace(remoteGame.Metadata?.DisplayTitle)
                ? remoteGame.Metadata.DisplayTitle!
                : GameLibraryService.CleanDisplayTitle(!string.IsNullOrWhiteSpace(remoteGame.GameTitle) ? remoteGame.GameTitle : (proj?.Snapshot.Title ?? remoteGame.GameId));

            var titleTb = new TextBlock
            {
                Text = displayTitle,
                FontSize = 14,
                FontWeight = FontWeight.Bold,
                Foreground = Brush.Parse("#F8FAFC"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(titleTb, 1);
            leftTitle.Children.Add(titleTb);
            Grid.SetColumn(leftTitle, 0);
            topRow.Children.Add(leftTitle);

            var badgesPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            string deviceVer = !string.IsNullOrWhiteSpace(remoteGame.PortVersion)
                ? PortVersionService.FormatDisplay(remoteGame.PortVersion)
                : (!string.IsNullOrWhiteSpace(remoteGame.ActiveVersion) ? remoteGame.ActiveVersion : "Installed");
            badgesPanel.Children.Add(MakePill(deviceVer, "#1E293B", "#475569", "#E2E8F0"));

            bool pcHasRom = proj is not null && !string.IsNullOrWhiteSpace(proj.RomFilePath) && File.Exists(proj.RomFilePath);

            Grid.SetColumn(badgesPanel, 1);
            topRow.Children.Add(badgesPanel);
            cardStack.Children.Add(topRow);

            var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };

            var pushBuildBtn = new Button
            {
                Classes = { "primaryPillBtn" },
                Content = "Push RC Build",
                MinHeight = 30,
                Padding = new Thickness(12, 4),
                FontSize = 11.5,
                IsEnabled = proj is not null && targets.HasAnyBinary
            };
            if (proj is not null)
            {
                pushBuildBtn.Click += (_, _) => _ = PushRcBuildAsync(proj);
            }

            var pushRomBtn = new Button
            {
                Classes = { "secondaryPillBtn" },
                Content = "Push ROM",
                MinHeight = 30,
                Padding = new Thickness(12, 4),
                FontSize = 11.5,
                IsEnabled = pcHasRom
            };
            if (proj is not null)
            {
                pushRomBtn.Click += (_, _) => _ = PushRomAsync(proj);
            }

            bool hasMemcard = proj is not null && _syncService?.HasLocalSaveFiles(proj.Snapshot.PcPortDir) == true;

            var pushSavesBtn = new Button
            {
                Classes = { "secondaryPillBtn" },
                Content = "Send Saves",
                MinHeight = 30,
                Padding = new Thickness(12, 4),
                FontSize = 11.5,
                IsEnabled = hasMemcard
            };
            if (proj is not null)
            {
                pushSavesBtn.Click += (_, _) => _ = PushSavesAsync(proj);
            }

            var pullSavesBtn = new Button
            {
                Classes = { "secondaryPillBtn" },
                Content = "Pull Saves",
                MinHeight = 30,
                Padding = new Thickness(12, 4),
                FontSize = 11.5,
                IsEnabled = proj is not null && !string.IsNullOrWhiteSpace(proj.Snapshot.PcPortDir)
            };
            if (proj is not null)
            {
                pullSavesBtn.Click += (_, _) => _ = PullSavesAsync(proj);
            }

            btnRow.Children.Add(pushBuildBtn);
            btnRow.Children.Add(pushRomBtn);
            btnRow.Children.Add(pushSavesBtn);
            btnRow.Children.Add(pullSavesBtn);
            cardStack.Children.Add(btnRow);

            card.Child = cardStack;
            GamesStack.Children.Add(card);
        }
    }

    private static Border MakePill(string text, string bgHex, string borderHex, string fgHex) => new()
    {
        Background = Brush.Parse(bgHex),
        BorderBrush = Brush.Parse(borderHex),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(5),
        Padding = new Thickness(7, 2),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brush.Parse(fgHex)
        }
    };

    private void RefreshConflictsUi()
    {
        PcConflictsStack.Children.Clear();
        if (_syncService is null) return;

        HandheldDeviceItem? active = GetSelectedDeviceItem();
        if (active is null) return;

        var installedGameIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_remoteGamesByPeer.TryGetValue(active.PeerId, out List<InstalledGameState>? installed))
        {
            foreach (InstalledGameState g in installed)
            {
                if (!string.IsNullOrWhiteSpace(g.GameId)) installedGameIds.Add(g.GameId);
            }
        }

        string? liveAlias = active.LivePeer?.Alias?.Trim();

        var conflicts = _syncService.ListAllPcSaveConflicts()
            .Where(item =>
            {
                string src = (item.Conflict.SourceDevice ?? "").Trim();
                bool matchesDeviceName = string.Equals(src, active.Alias, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(liveAlias) && string.Equals(src, liveAlias, StringComparison.OrdinalIgnoreCase));
                bool matchesInstalledGame = installedGameIds.Contains(SyncPathHelper.SlugifyGameId(item.Project.Snapshot.Title))
                    || (!string.IsNullOrWhiteSpace(item.Conflict.GameId) && installedGameIds.Contains(item.Conflict.GameId));
                return matchesDeviceName || matchesInstalledGame;
            })
            .ToList();

        if (conflicts.Count == 0)
        {
            PcConflictsStack.Children.Add(new TextBlock
            {
                Text = "No pending PC save conflicts.",
                FontSize = 12,
                Foreground = Brush.Parse("#64748B")
            });
            return;
        }

        foreach (var (proj, c) in conflicts)
        {
            var card = new Border
            {
                Background = Brush.Parse("#2B1A12"),
                BorderBrush = Brush.Parse("#F97316"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10)
            };
            var stack = new StackPanel { Spacing = 6 };
            stack.Children.Add(new TextBlock
            {
                Text = $"{GameLibraryService.CleanDisplayTitle(proj.Snapshot.Title)} ({c.SourceDevice})",
                FontSize = 12.5,
                FontWeight = FontWeight.Bold,
                Foreground = Brush.Parse("#FED7AA")
            });
            stack.Children.Add(new TextBlock
            {
                Text = c.Summary,
                FontSize = 11.5,
                Foreground = Brush.Parse("#FDBA74"),
                TextWrapping = TextWrapping.Wrap
            });

            var btns = new WrapPanel { Orientation = Orientation.Horizontal };
            string portDir = proj.Snapshot.PcPortDir ?? "";
            string memcardDir = IOPath.Combine(portDir, "userdata", "memcard");
            string backupDir = IOPath.Combine(portDir, "userdata", "saves_backup");

            var keepBtn = new Button { Classes = { "secondaryPillBtn" }, Content = "Keep PC", Margin = new Thickness(0, 2, 6, 0) };
            keepBtn.Click += (_, _) =>
            {
                SaveStagingManager.ResolveConflict(c.StagingDir, memcardDir, backupDir, SaveConflictResolution.KeepLocal);
                RefreshConflictsUi();
            };

            var useBtn = new Button { Classes = { "primaryPillBtn" }, Content = "Use Handheld", Margin = new Thickness(0, 2, 6, 0) };
            useBtn.Click += (_, _) =>
            {
                SaveStagingManager.ResolveConflict(c.StagingDir, memcardDir, backupDir, SaveConflictResolution.UseIncoming);
                RefreshConflictsUi();
            };

            var bothBtn = new Button { Classes = { "secondaryPillBtn" }, Content = "Keep Both", Margin = new Thickness(0, 2, 0, 0) };
            bothBtn.Click += (_, _) =>
            {
                SaveStagingManager.ResolveConflict(c.StagingDir, memcardDir, backupDir, SaveConflictResolution.KeepBoth);
                RefreshConflictsUi();
            };

            btns.Children.Add(keepBtn);
            btns.Children.Add(useBtn);
            btns.Children.Add(bothBtn);
            stack.Children.Add(btns);
            card.Child = stack;
            PcConflictsStack.Children.Add(card);
        }
    }

    private async Task PushRcBuildAsync(ResolvedProjectRecord proj)
    {
        if (_busy || _syncService is null) return;
        var target = ResolveTarget();
        if (target is null)
        {
            StatusText.Text = "No linked handheld reachable on LAN.";
            return;
        }
        string? portDir = proj.Snapshot.PcPortDir;
        if (string.IsNullOrWhiteSpace(portDir)) return;

        string cleanTitle = GameLibraryService.CleanDisplayTitle(proj.Snapshot.Title);
        _busy = true;
        TransferProgress.IsVisible = true;
        TransferProgress.Value = 0;
        string tmpZip = IOPath.Combine(IOPath.GetTempPath(), $"golem_rc_{Guid.NewGuid():N}.zip");
        try
        {
            string gameId = SyncPathHelper.SlugifyGameId(proj.Snapshot.Title);
            UnifiedGameEntry? unified = _syncService.FindUnifiedByIdOrTitle(gameId, proj.Snapshot.Title);
            PortTargetDiscovery targets = GolemBuildSyncService.DiscoverEffectivePortTargets(proj, unified, portDir, proj.Snapshot.PlatformId);
            PortVersionInfo portVer = PortVersionService.EnsureAutoVersioned(portDir, targets);
            string version = PortVersionService.FormatDisplay(portVer.Version);
            StatusText.Text = $"Checking installed files for {cleanTitle}...";
            (ReleaseFileIndex? remoteIndex, string indexReason) = await _syncService.Client.GetRemoteGameFileIndexDetailedAsync(
                target.Value.Host,
                target.Value.Port,
                gameId,
                authToken: target.Value.AuthToken);

            if (remoteIndex is null)
            {
                AppendLog($"Full transfer for {cleanTitle} (delta index unavailable: {indexReason})");
            }

            StatusText.Text = remoteIndex is not null
                ? $"Packing delta for {cleanTitle} ({version})..."
                : $"Packing {cleanTitle} ({version})...";
            AppendLog(remoteIndex is not null
                ? $"Packing delta for {cleanTitle} ({version})..."
                : $"Packing {cleanTitle} ({version})...");

            GameMetadataPayload? meta = _syncService.BuildMetadataPayload(unified, proj);
            (string? coverPath, string? heroPath) = _syncService.ResolveArtworkPaths(unified, proj);

            (_, ReleaseManifest packedManifest) = await ReleaseBundlePacker.PackRcBundleAsync(
                proj.Snapshot.Title,
                proj.Snapshot.PlatformId,
                portDir,
                proj.RomFilePath,
                version,
                _syncService.GetDeviceAlias(),
                tmpZip,
                includeMods: true,
                metadata: meta,
                coverImagePath: coverPath,
                heroImagePath: heroPath,
                nativeExePath: targets.WindowsExePath,
                portVersion: portVer.Version,
                versionNotes: portVer.Notes,
                nativeGameRoot: targets.NativeGameRoot,
                baseFileIndex: remoteIndex);

            long zipLen = File.Exists(tmpZip) ? new FileInfo(tmpZip).Length : 0;
            if (packedManifest.IsDelta)
            {
                string deltaInfo = $"Sending delta for {cleanTitle} ({packedManifest.ChangedFileCount}/{packedManifest.TotalFileCount} files, {SyncPathHelper.FormatBytes(zipLen)})...";
                StatusText.Text = deltaInfo;
                AppendLog(deltaInfo);
            }

            var progress = new Progress<TransferProgress>(p =>
            {
                TransferProgress.Value = p.Percentage;
                StatusText.Text = $"{p.Operation}: {p.FileName} ({p.Percentage:0.0}%)";
            });

            ReleaseManifest? installed;
            try
            {
                installed = await _syncService.Client.PushReleaseAsync(target.Value.Host, target.Value.Port, tmpZip, progress, authToken: target.Value.AuthToken);
            }
            catch (HttpRequestException ex) when (packedManifest.IsDelta && ex.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.BadRequest)
            {
                StatusText.Text = $"Delta mismatch for {cleanTitle} — packing full build ({version})...";
                AppendLog($"Delta mismatch for {cleanTitle} — falling back to full build.");
                try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
                await ReleaseBundlePacker.PackRcBundleAsync(
                    proj.Snapshot.Title,
                    proj.Snapshot.PlatformId,
                    portDir,
                    proj.RomFilePath,
                    version,
                    _syncService.GetDeviceAlias(),
                    tmpZip,
                    includeMods: true,
                    metadata: meta,
                    coverImagePath: coverPath,
                    heroImagePath: heroPath,
                    nativeExePath: targets.WindowsExePath,
                    portVersion: portVer.Version,
                    versionNotes: portVer.Notes,
                    nativeGameRoot: targets.NativeGameRoot,
                    baseFileIndex: null);
                installed = await _syncService.Client.PushReleaseAsync(target.Value.Host, target.Value.Port, tmpZip, progress, authToken: target.Value.AuthToken);
            }
            string msg = installed is not null
                ? $"Sent {cleanTitle} ({installed.Version})"
                : $"Sent {cleanTitle} ({version})";
            StatusText.Text = msg;
            AppendLog(msg);
            _ = FetchSelectedDeviceGamesAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Send failed: {cleanTitle} ({ex.Message})";
            AppendLog($"Send failed: {cleanTitle}");
        }
        finally
        {
            TransferProgress.IsVisible = false;
            _busy = false;
            try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
        }
    }

    private async Task PushRomAsync(ResolvedProjectRecord proj)
    {
        if (_busy || _syncService is null || string.IsNullOrWhiteSpace(proj.RomFilePath) || !File.Exists(proj.RomFilePath)) return;
        var target = ResolveTarget();
        if (target is null)
        {
            StatusText.Text = "No linked handheld reachable on LAN.";
            return;
        }

        string cleanTitle = GameLibraryService.CleanDisplayTitle(proj.Snapshot.Title);
        _busy = true;
        TransferProgress.IsVisible = true;
        TransferProgress.Value = 0;
        try
        {
            var progress = new Progress<TransferProgress>(p =>
            {
                TransferProgress.Value = p.Percentage;
                StatusText.Text = $"{p.Operation}: {p.FileName} ({p.Percentage:0.0}%)";
            });

            string gameId = SyncPathHelper.SlugifyGameId(proj.Snapshot.Title);
            var (skipped, _) = await _syncService.Client.PushRomAsync(target.Value.Host, target.Value.Port, proj.RomFilePath, proj.Snapshot.PlatformId, progress, gameId, authToken: target.Value.AuthToken);
            string msg = skipped
                ? $"ROM up to date: {cleanTitle}"
                : $"Sent ROM: {cleanTitle}";
            StatusText.Text = msg;
            AppendLog(msg);
            _ = FetchSelectedDeviceGamesAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"ROM send failed: {cleanTitle} ({ex.Message})";
            AppendLog($"ROM send failed: {cleanTitle}");
        }
        finally
        {
            TransferProgress.IsVisible = false;
            _busy = false;
        }
    }

    private async Task PushSavesAsync(ResolvedProjectRecord proj)
    {
        if (_busy || _syncService is null || string.IsNullOrWhiteSpace(proj.Snapshot.PcPortDir)) return;
        var target = ResolveTarget();
        if (target is null)
        {
            StatusText.Text = "No linked handheld reachable on LAN.";
            return;
        }

        string cleanTitle = GameLibraryService.CleanDisplayTitle(proj.Snapshot.Title);
        if (!_syncService.HasLocalSaveFiles(proj.Snapshot.PcPortDir))
        {
            StatusText.Text = $"No saves: {cleanTitle}";
            AppendLog($"No saves: {cleanTitle}");
            return;
        }

        _busy = true;
        try
        {
            var sendTarget = new HandheldSendTarget(
                _activeDetailPeerId ?? target.Value.Host,
                target.Value.Alias,
                target.Value.Host,
                target.Value.Port,
                target.Value.AuthToken,
                true);
            SaveSendGameResult res = await _syncService.SendSavesToTargetAsync(proj, sendTarget);
            StatusText.Text = GolemBuildSyncService.FormatShortSaveSyncLog(
                "→",
                proj.Snapshot.Title,
                res.Status ?? (res.Success ? SaveSyncStatus.AutoPromoted : SaveSyncStatus.ConflictHeld),
                res.Success ? null : res.Message);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Save sync failed: {cleanTitle} ({ex.Message})";
            AppendLog($"Save sync failed: {cleanTitle}");
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task PullSavesAsync(ResolvedProjectRecord proj)
    {
        if (_busy || _syncService is null || string.IsNullOrWhiteSpace(proj.Snapshot.PcPortDir)) return;
        var target = ResolveTarget();
        if (target is null)
        {
            StatusText.Text = "No linked handheld reachable on LAN.";
            return;
        }

        _busy = true;
        string tmpZip = IOPath.Combine(IOPath.GetTempPath(), $"golem_pull_{Guid.NewGuid():N}.zip");
        try
        {
            string gameId = SyncPathHelper.SlugifyGameId(proj.Snapshot.Title);
            await _syncService.Client.PullSavesAsync(target.Value.Host, target.Value.Port, gameId, tmpZip, authToken: target.Value.AuthToken);

            string portDir = proj.Snapshot.PcPortDir;
            string memcardDir = IOPath.Combine(portDir, "userdata", "memcard");
            string revStatePath = IOPath.Combine(portDir, "userdata", "save_revision.json");
            SaveRevisionState localRev = SaveRevisionTracker.RefreshAndGetState(memcardDir, revStatePath, gameId, "Golem");
            SaveSyncResponse resp = await SaveStagingManager.StageAndEvaluateIncomingSaveZipAsync(
                tmpZip,
                memcardDir,
                IOPath.Combine(portDir, "userdata", "saves_staging"),
                IOPath.Combine(portDir, "userdata", "saves_backup"),
                gameId,
                proj.Snapshot.Title,
                proj.Snapshot.PlatformId,
                localRev,
                revStatePath,
                target.Value.Alias);

            string shortMsg = GolemBuildSyncService.FormatShortSaveSyncLog("←", proj.Snapshot.Title, resp.Status, resp.Message);
            StatusText.Text = shortMsg;
            AppendLog(shortMsg);
            RefreshConflictsUi();
            ProjectsRefreshRequested?.Invoke();
        }
        catch (Exception ex)
        {
            string cleanTitle = GameLibraryService.CleanDisplayTitle(proj.Snapshot.Title);
            StatusText.Text = $"Save sync failed: {cleanTitle} ({ex.Message})";
            AppendLog($"Save sync failed: {cleanTitle}");
        }
        finally
        {
            _busy = false;
            try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
        }
    }

    private void OnCancelLinkDeviceModalClicked(object? sender, RoutedEventArgs e)
        => CloseAddDeviceModal();

    private void OnLinkDevicePinTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_formattingPin || LinkDevicePinBox is null) return;
        _formattingPin = true;
        try
        {
            string raw = LinkDevicePinBox.Text ?? "";
            int oldCaret = Math.Clamp(LinkDevicePinBox.CaretIndex, 0, raw.Length);
            int digitsBeforeCaret = 0;
            for (int i = 0; i < oldCaret; i++)
            {
                if (char.IsDigit(raw[i])) digitsBeforeCaret++;
            }

            string digits = new string(raw.Where(char.IsDigit).Take(6).ToArray());
            if (digits.Length == 3 && string.Equals(raw, digits + " ", StringComparison.Ordinal))
            {
                return;
            }

            string formatted = digits.Length > 3 ? $"{digits[..3]} {digits[3..]}" : digits;
            if (!string.Equals(raw, formatted, StringComparison.Ordinal))
            {
                LinkDevicePinBox.Text = formatted;
                int targetCaret = Math.Clamp(digitsBeforeCaret <= 3 ? digitsBeforeCaret : digitsBeforeCaret + 1, 0, formatted.Length);
                LinkDevicePinBox.CaretIndex = targetCaret;
                LinkDevicePinBox.SelectionStart = targetCaret;
                LinkDevicePinBox.SelectionEnd = targetCaret;
            }
        }
        finally
        {
            _formattingPin = false;
        }
    }

    private void OnLinkDeviceInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            OnConfirmLinkDeviceClicked(sender, new RoutedEventArgs());
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseAddDeviceModal();
        }
    }

    private async void OnConfirmLinkDeviceClicked(object? sender, RoutedEventArgs e)
    {
        if (_linkingDevice || _syncService is null) return;

        string pin = new string((LinkDevicePinBox.Text ?? "").Where(char.IsDigit).ToArray());
        string name = (LinkDeviceNameBox.Text ?? "").Trim();
        string manualIp = (_registry?.GetBackupDeviceIp() ?? "").Trim();

        if (pin.Length != 6)
        {
            LinkDeviceStatusText.Foreground = Brush.Parse("#F87171");
            LinkDeviceStatusText.Text = "Please enter the exact 6-digit PIN displayed on Golem Play.";
            LinkDeviceStatusText.IsVisible = true;
            return;
        }
        if (string.IsNullOrWhiteSpace(name))
        {
            LinkDeviceStatusText.Foreground = Brush.Parse("#F87171");
            LinkDeviceStatusText.Text = "Please enter a name for this device (e.g. Steam Deck).";
            LinkDeviceStatusText.IsVisible = true;
            return;
        }

        _linkingDevice = true;
        ConfirmLinkDeviceBtn.IsEnabled = false;
        ConfirmLinkDeviceBtn.Content = "Adding...";
        LinkDeviceStatusText.Foreground = Brush.Parse("#93C5FD");
        LinkDeviceStatusText.Text = "Searching LAN and verifying 6-digit PIN...";
        LinkDeviceStatusText.IsVisible = true;

        try
        {
            var (success, message, device) = await _syncService.LinkHandheldByPinAsync(name, pin, manualIp);
            if (!success || device is null)
            {
                LinkDeviceStatusText.Foreground = Brush.Parse("#F87171");
                LinkDeviceStatusText.Text = message;
                LinkDeviceStatusText.IsVisible = true;
                return;
            }

            LinkDeviceModalOverlay.IsVisible = false;
            StatusText.Text = message;
            AppendLog(message);
            RefreshLinkedDevicesUi();
            OpenDeviceDetail(device.PeerId);
        }
        catch (Exception ex)
        {
            LinkDeviceStatusText.Foreground = Brush.Parse("#F87171");
            LinkDeviceStatusText.Text = $"Pairing failed: {ex.Message}";
            LinkDeviceStatusText.IsVisible = true;
        }
        finally
        {
            _linkingDevice = false;
            ConfirmLinkDeviceBtn.Content = "Add Device";
            ConfirmLinkDeviceBtn.IsEnabled = true;
        }
    }

    private void UnlinkDevice(PairedPeerRecord dev)
    {
        if (_syncService is null) return;
        _remoteGamesByPeer.Remove(dev.PeerId);
        _remoteGamesErrorByPeer.Remove(dev.PeerId);
        bool wasOpen = string.Equals(_activeDetailPeerId, dev.PeerId, StringComparison.OrdinalIgnoreCase);
        if (wasOpen)
        {
            _activeDetailPeerId = null;
        }
        _syncService.UnlinkPlayDevice(dev.PeerId);
        StatusText.Text = $"Unlinked '{dev.Alias}'.";
        RefreshLinkedDevicesUi();
        if (wasOpen)
        {
            DetailViewStateChanged?.Invoke();
        }
    }

    private void OnTogglePrimaryDeviceClicked(object? sender, RoutedEventArgs e)
    {
        if (_syncService is null) return;
        HandheldDeviceItem? active = GetSelectedDeviceItem();
        if (active?.Paired is null) return;
        bool nextPrimary = !active.IsPrimary;
        _syncService.SetPrimaryPlayDevice(nextPrimary ? active.PeerId : null);
        StatusText.Text = nextPrimary
            ? $"★ Marked '{active.Alias}' as Primary device — saves will auto-sync."
            : $"Unmarked '{active.Alias}' as Primary device.";
        RefreshLinkedDevicesUi();
    }

    private void OnUnlinkSelectedDeviceClicked(object? sender, RoutedEventArgs e)
    {
        HandheldDeviceItem? active = GetSelectedDeviceItem();
        if (active?.Paired is null) return;
        UnlinkDevice(active.Paired);
    }

    private async void OnRefreshLanClicked(object? sender, RoutedEventArgs e)
    {
        if (_syncService is null) return;
        await _syncService.RefreshDiscoveryAsync();
        RefreshLinkedDevicesUi();
        if (IsDeviceDetailOpen)
        {
            await FetchSelectedDeviceGamesAsync();
        }
    }

    private void AppendLog(string message)
    {
        _logSb.AppendLine($"[{DateTime.Now:HH:mm:ss}] {message}");
        LogText.Text = _logSb.ToString();
    }
}
