using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DecompObserver.Models;
using DecompObserver.Services;
using Golem.Sync;

namespace DecompObserver.Views;

public partial class PortWorkspaceView : UserControl
{
    private sealed record ResPreset(string Label4x3, string Label16x9, int W4x3, int H4x3, int W16x9, int H16x9);

    private static readonly ResPreset[] ResolutionTiers =
    [
        new("Desktop Native (Default)", "Desktop Native (Default)", 0, 0, 0, 0),
        new("320 x 240 (240p)",      "426 x 240 (240p)",      320, 240, 426, 240),
        new("640 x 480 (480p)",      "854 x 480 (480p)",      640, 480, 854, 480),
        new("960 x 720 (720p)",      "1280 x 720 (720p)",     960, 720, 1280, 720),
        new("1200 x 900 (900p)",     "1600 x 900 (900p)",     1200, 900, 1600, 900),
        new("1440 x 1080 (1080p)",   "1920 x 1080 (1080p)",   1440, 1080, 1920, 1080),
        new("1920 x 1440 (1440p)",   "2560 x 1440 (1440p)",   1920, 1440, 2560, 1440),
        new("2880 x 2160 (4K)",      "3840 x 2160 (4K)",      2880, 2160, 3840, 2160)
    ];

    private const int CustomResIndex = 8;

    private sealed record GameSpecificEditor(
        string? Section,
        string Key,
        JsonValueKind OriginalKind,
        bool IsInteger,
        Func<JsonNode?> ReadNode);

    private static readonly HashSet<string> BaselineSettingKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "version",
        "rom_path",
        "display.api",
        "display.display_mode",
        "display.fullscreen",
        "display.widescreen",
        "display.render_width",
        "display.render_height",
        "display.window_width",
        "display.window_height",
        "display.internal_scale",
        "display.native_scale",
        "display.vsync",
        "display.frame_rate",
        "display.native_msaa",
        "display.scaling",
        "display.sharpen",
        "audio.volume",
        "audio.mute",
        "controls.input_api",
        "controls.classic_controls",
        "controls.rumble",
        "controls.deadzone",
        "controls.swap_z_and_l",
        "controls.swap_left_stick_and_dpad",
        "quicksave.save_key",
        "quicksave.load_key",
        "quicksave.slots"
    };

    private static readonly HashSet<string> UpperAcronyms = new(StringComparer.OrdinalIgnoreCase)
    {
        "hud", "fov", "rt", "aa", "msaa", "lod", "2d", "3d", "fps", "x", "y", "z", "n64", "ps2", "ps1", "api"
    };

    private GameCanvasSnapshot? _snapshot;
    private PortBoilerplateReport _report = new();
    private bool _loadingUi = true;
    private int _loadUiGen;
    private bool _isPortReadyToLaunch;
    private GameControlsConfig? _controlsConfig;
    private bool _controlsDirty;
    private bool _controlsJustUpdated;
    private ControlBindingEntry? _capturingEntry;
    private bool _capturingIsController;
    private Button? _capturingButton;
    private bool _captureReadyForPointer;
    private TopLevel? _captureTopLevel;
    private ushort _xinputPrevButtons;
    private bool _xinputPrevLt;
    private bool _xinputPrevRt;
    private int _xinputPrevLxDir;
    private int _xinputPrevLyDir;
    private int _xinputPrevRxDir;
    private int _xinputPrevRyDir;
    private readonly List<int> _linuxJsFds = [];
    private readonly Dictionary<(int Fd, int Num), short> _linuxJsAxes = [];

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int LinuxOpen(string pathname, int flags);

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "read", SetLastError = true)]
    private static extern nint LinuxRead(int fd, byte[] buf, nint count);

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int LinuxClose(int fd);

    private void CloseLinuxJsDevices()
    {
        foreach (int fd in _linuxJsFds)
        {
            try { LinuxClose(fd); } catch { }
        }
        _linuxJsFds.Clear();
        _linuxJsAxes.Clear();
    }

    private void OpenLinuxJsDevices()
    {
        CloseLinuxJsDevices();
        if (!OperatingSystem.IsLinux()) return;
        const int O_RDONLY = 0;
        const int O_NONBLOCK = 2048;
        byte[] buf = new byte[8];
        for (int i = 0; i < 4; i++)
        {
            string dev = $"/dev/input/js{i}";
            if (!File.Exists(dev)) continue;
            try
            {
                int fd = LinuxOpen(dev, O_RDONLY | O_NONBLOCK);
                if (fd < 0) continue;
                _linuxJsFds.Add(fd);
                // Drain initial synthetic events so baseline isn't falsely triggered
                while (LinuxRead(fd, buf, 8) == 8)
                {
                    short val = BitConverter.ToInt16(buf, 4);
                    byte type = buf[6];
                    byte num = buf[7];
                    if ((type & 0x02) != 0)
                    {
                        _linuxJsAxes[(fd, num)] = val;
                    }
                }
            }
            catch { }
        }
    }
    private readonly List<GameSpecificEditor> _gameSpecificEditors = [];
    private readonly DispatcherTimer _autoSaveTimer;
    private readonly DispatcherTimer _pcLaunchSaveTimer;
    private readonly DispatcherTimer _captureTimeoutTimer;
    private readonly DispatcherTimer _xinputPollTimer;
    private bool _suppressTabSelectionEvent;
    private string _portBadgeText = "PC PORT";
    private bool _canLaunchPort;
    private bool _headerProgressVisible;
    private string _headerProgressLabel = "PC PORT CODEBASE WIRING";
    private string _headerProgressValue = "";
    private string _headerProgressColorHex = "#38BDF8";
    private double _headerProgressPercent;

    public event Action? SettingsSaved;
    public event Action<GameCanvasSnapshot>? OpenModdedRequested;
    public event Action<GameCanvasSnapshot>? GeneratePromptRequested;
    public event Action<GameCanvasSnapshot>? PushToHandheldRequested;
    public event Func<GameCanvasSnapshot, string?, Task<string>>? SendSavesToHandheldRequested;
    public Func<List<(string PeerId, string Label)>>? ResolveHandheldTargets;
    public event Action? ActiveTabChanged;
    public event Action? ModsPrepareRequested;
    public event Action? ModsConnectRequested;
    public event Action<string>? ActionFeedbackRequested;
    public event Action? HeaderProgressChanged;

    public ModDetailWorkspaceView ModDetailWorkspaceHostControl => ModDetailWorkspaceHost;
    public string PortBadgeText => _portBadgeText;
    public bool IsPcInGameControlsVisible => PcInGameControlsPanel?.IsVisible ?? false;
    public bool CanLaunchPort => _canLaunchPort;
    public bool CanVerifyPort
        => _snapshot is not null
            && !string.Equals(_snapshot.PlatformId, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(_report.PortDir)
            && Directory.Exists(_report.PortDir);
    public bool IsVerifyPortButtonVisible => CanVerifyPort;
    public bool IsSendSavesButtonVisible => McSendSavesBtn is not null && AreConsolePortTabsVisible;
    public (bool Visible, string Label, string Value, string ColorHex, double Percent) GetHeaderProgressSummary()
        => (_headerProgressVisible, _headerProgressLabel, _headerProgressValue, _headerProgressColorHex, _headerProgressPercent);
    public void TriggerVerifyPort() => OnVerifyPortClicked(null, new RoutedEventArgs());
    public void TriggerPushToHandheld() => OnPushToHandheldClicked(null, new RoutedEventArgs());
    public bool IsMainTabsVisible => MainTabs?.IsVisible ?? false;
    public bool AreConsolePortTabsVisible => GeneralTabItem?.IsVisible == true && MainTabs?.IsVisible == true;
    public bool IsPcDeployPanelVisible => PcDeployPanel?.IsVisible ?? false;
    public string ActiveSettingsJsonPath => _report.SettingsJsonPath ?? "";
    public int GameSpecificSettingsCount => _gameSpecificEditors.Count;
    public bool IsAutoSavePending => _autoSaveTimer.IsEnabled || _pcLaunchSaveTimer.IsEnabled;
    public bool HasLogTab => LogTabItem is not null;
    public bool HasModsTab => ModsTabItem is not null;
    public bool IsModsTabSelected => ModsTabItem is not null && ReferenceEquals(MainTabs?.SelectedItem, ModsTabItem);
    public bool IsModsTabVisible => ModsTabItem?.IsVisible == true && MainTabs?.IsVisible == true;
    public string PortLogMeta => PortLogMetaText?.Text ?? "";
    public bool IsUpdateControlsButtonVisible => UpdateControlsBtn?.IsVisible == true && ConsoleControlsGrid?.IsVisible == true;
    public bool HasUnsavedControlChanges => _controlsDirty;

    public PortWorkspaceView()
    {
        InitializeComponent();

        _autoSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _autoSaveTimer.Tick += (_, _) =>
        {
            _autoSaveTimer.Stop();
            SaveSettingsToDisk();
        };

        _pcLaunchSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _pcLaunchSaveTimer.Tick += (_, _) =>
        {
            _pcLaunchSaveTimer.Stop();
            SavePcLaunchConfig(notify: false);
        };

        _captureTimeoutTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _captureTimeoutTimer.Tick += (_, _) => CancelActiveCapture();

        _xinputPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _xinputPollTimer.Tick += (_, _) => PollControllerCapture();

        Unloaded += (_, _) => CancelActiveCapture();

        PopulateStaticComboOptions();
        PopulateControlsUi();
        PortLogService.LogUpdated += OnPortLogFileUpdated;
    }

    public void SelectTab(int index)
    {
        if (MainTabs.ItemCount <= 0) return;
        MainTabs.SelectedIndex = Math.Clamp(index, 0, MainTabs.ItemCount - 1);
    }

    public void SelectModsTab()
    {
        if (MainTabs is null || ModsTabItem is null) return;
        ModsTabItem.IsVisible = true;
        MainTabs.IsVisible = true;
        _suppressTabSelectionEvent = true;
        try
        {
            MainTabs.SelectedItem = ModsTabItem;
        }
        finally
        {
            _suppressTabSelectionEvent = false;
        }
    }

    public void SelectDefaultPortTab()
    {
        if (MainTabs is null) return;
        _suppressTabSelectionEvent = true;
        try
        {
            if (GeneralTabItem?.IsVisible == true)
            {
                MainTabs.SelectedItem = GeneralTabItem;
            }
        }
        finally
        {
            _suppressTabSelectionEvent = false;
        }
    }

    private void SetConsoleTabsVisible(bool visible)
    {
        if (GeneralTabItem is not null) GeneralTabItem.IsVisible = visible;
        if (DisplayTabItem is not null) DisplayTabItem.IsVisible = visible;
        if (ControlsTabItem is not null) ControlsTabItem.IsVisible = visible;
        if (GameSettingsTabItem is not null) GameSettingsTabItem.IsVisible = visible;
        if (WiringTabItem is not null) WiringTabItem.IsVisible = visible;
        if (LogTabItem is not null) LogTabItem.IsVisible = visible;
    }

    public void Bind(GameCanvasSnapshot? snapshot, bool preserveSubTab = false)
    {
        CancelActiveCapture();
        _autoSaveTimer.Stop();
        _pcLaunchSaveTimer.Stop();
        if (VerifyPortBanner is not null) VerifyPortBanner.IsVisible = false;

        _snapshot = snapshot;
        if (snapshot is null)
        {
            _report = new PortBoilerplateReport
            {
                GameTitle = "None",
                PortName = "None",
                TotalCount = PortBoilerplateAuditor.Ps2StandardCapabilityCount
            };
            _portBadgeText = "PC PORT";
            _canLaunchPort = false;
            _headerProgressVisible = false;
            _headerProgressLabel = "PC PORT CODEBASE WIRING";
            _headerProgressValue = "Select a game from the top selector";
            _headerProgressColorHex = "#38BDF8";
            _headerProgressPercent = 0.0;
            WiringRowsPanel.Children.Clear();
            HybridPrepBanner.IsVisible = false;
            PopulatePortLog();
            if (PcDeployPanel is not null) PcDeployPanel.IsVisible = false;
            if (VerifyPortBanner is not null) VerifyPortBanner.IsVisible = false;
            if (BannersPanel is not null) BannersPanel.IsVisible = false;
            SetConsoleTabsVisible(true);
            if (ModsTabItem is not null) ModsTabItem.IsVisible = true;
            if (MainTabs is not null)
            {
                MainTabs.IsVisible = true;
                _suppressTabSelectionEvent = true;
                try { MainTabs.SelectedItem = GeneralTabItem; }
                finally { _suppressTabSelectionEvent = false; }
            }
            if (ModDetailWorkspaceHost is not null) ModDetailWorkspaceHost.IsVisible = false;
            if (ModsEmptyStateBorder is not null) ModsEmptyStateBorder.IsVisible = false;
            HeaderProgressChanged?.Invoke();
            return;
        }

        _report = snapshot.PortReport ?? new PortBoilerplateReport
        {
            GameTitle = snapshot.Title,
            PlatformLabel = snapshot.PlatformId.ToUpperInvariant(),
            PortName = "None",
            WiredCount = 0,
            TotalCount = PortBoilerplateAuditor.Ps2StandardCapabilityCount
        };

        bool isPc = string.Equals(snapshot.PlatformId, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase);
        SetConsoleTabsVisible(!isPc);
        if (ModsTabItem is not null) ModsTabItem.IsVisible = true;
        if (MainTabs is not null)
        {
            MainTabs.IsVisible = true;
            _suppressTabSelectionEvent = true;
            try
            {
                if (isPc)
                {
                    MainTabs.SelectedItem = ModsTabItem;
                }
                else if (!preserveSubTab
                    || MainTabs.SelectedItem is null
                    || (MainTabs.SelectedItem is TabItem activeItem && !activeItem.IsVisible))
                {
                    MainTabs.SelectedItem = GeneralTabItem;
                }
            }
            finally
            {
                _suppressTabSelectionEvent = false;
            }
        }

        BindReportHeaderAndWiring();
        LoadPortVersionUi();
        UpdatePcDeployPanel();
        if (!isPc)
        {
            if (!string.IsNullOrEmpty(_report.PortDir)
                && Directory.Exists(_report.PortDir)
                && !string.IsNullOrEmpty(ResolveLaunchableExePath(snapshot, _report)))
            {
                ModWorkspaceService.EnsurePortModsDirectory(_report.PortDir);
            }
            LoadSettingsJsonIntoUi();
            PopulateMemoryCardInfo();
            PopulatePortLog();
        }
        else
        {
            PopulateControlsUi();
        }
    }

    public void BindMods(
        WorkspaceRegistryService registry,
        ModProjectEntry? activeMod,
        bool hasVanillaPage,
        bool canPrepareMod)
    {
        if (ModDetailWorkspaceHost is null || ModsEmptyStateBorder is null) return;
        if (activeMod is null)
        {
            ModDetailWorkspaceHost.IsVisible = false;
            ModsEmptyStateBorder.IsVisible = true;
            if (ModsEmptyPrepareBtn is not null)
            {
                ModsEmptyPrepareBtn.IsVisible = canPrepareMod;
            }
            return;
        }

        ModsEmptyStateBorder.IsVisible = false;
        ModDetailWorkspaceHost.IsVisible = true;
        ModDetailWorkspaceHost.Bind(registry, activeMod);
        ModDetailWorkspaceHost.SetHasVanillaPage(hasVanillaPage);
    }

    public void BindModsOnly(WorkspaceRegistryService registry, ModProjectEntry activeMod)
    {
        CancelActiveCapture();
        _autoSaveTimer.Stop();
        _pcLaunchSaveTimer.Stop();
        _snapshot = null;
        _canLaunchPort = false;
        _headerProgressVisible = false;

        if (PcDeployPanel is not null) PcDeployPanel.IsVisible = false;
        if (HybridPrepBanner is not null) HybridPrepBanner.IsVisible = false;
        if (BannersPanel is not null) BannersPanel.IsVisible = false;

        SetConsoleTabsVisible(false);
        if (ModsTabItem is not null) ModsTabItem.IsVisible = true;
        if (MainTabs is not null)
        {
            MainTabs.IsVisible = true;
            _suppressTabSelectionEvent = true;
            try
            {
                MainTabs.SelectedItem = ModsTabItem;
            }
            finally
            {
                _suppressTabSelectionEvent = false;
            }
        }

        BindMods(registry, activeMod, hasVanillaPage: false, canPrepareMod: false);
        HeaderProgressChanged?.Invoke();
    }

    private void PopulateStaticComboOptions()
    {
        _loadingUi = true;
        GraphicsApiCombo.ItemsSource = new[]
        {
            "Auto (Best Available)",
            "Vulkan (Recommended)",
            "Direct3D 12"
        };
        DisplayModeCombo.ItemsSource = new[]
        {
            "Windowed",
            "Borderless Windowed",
            "Fullscreen"
        };
        RebuildResolutionOptions(widescreen: false, preserveIndex: 0);
        FpsCombo.ItemsSource = new[] { "Native", "30", "60", "120", "240" };
        MsaaCombo.ItemsSource = new[] { "Off (1x)", "2x", "4x", "8x" };
        ScalingCombo.ItemsSource = new[] { "Sharp (Nearest)", "Smooth (Bilinear)" };
        _loadingUi = false;
    }

    private void PopulateControlsUi()
    {
        bool isPc = string.Equals(_snapshot?.PlatformId, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase);
        bool isN64 = string.Equals(_snapshot?.PlatformId, PlatformIds.N64, StringComparison.OrdinalIgnoreCase);

        if (ControlsTabItem is not null)
        {
            ControlsTabItem.Header = "Controls";
        }
        if (ConsoleControlsGrid is not null)
        {
            ConsoleControlsGrid.IsVisible = !isPc;
        }
        if (PcInGameControlsPanel is not null)
        {
            PcInGameControlsPanel.IsVisible = isPc;
        }

        if (isPc)
        {
            if (GraphicsApiPanel is not null) GraphicsApiPanel.IsVisible = false;
            PopulatePcLaunchConfigUi();
            UpdatePcLaunchStatusTexts();
            ActionBindingsRowsPanel?.Children.Clear();
            return;
        }

        if (GraphicsApiPanel is not null)
        {
            GraphicsApiPanel.IsVisible = isN64;
        }

        string gameTitle = _snapshot?.Title ?? "this game";

        if (ActionBindingsRowsPanel is null) return;
        ActionBindingsRowsPanel.Children.Clear();

        _controlsConfig ??= PortControlsTranslator.BuildDefaultConfig(gameTitle, _snapshot?.PlatformId ?? "");
        if (_controlsConfig.Bindings.Count == 0)
        {
            ActionBindingsRowsPanel.Children.Add(new TextBlock
            {
                Text = "No action controls defined for this game yet.",
                FontSize = 12,
                Foreground = ParseBrush("#64748B"),
                Margin = new Thickness(4, 6)
            });
            return;
        }

        foreach (ControlBindingEntry entry in _controlsConfig.Bindings)
        {
            var rowBorder = new Border
            {
                Background = ParseBrush("#131620"),
                BorderBrush = ParseBrush("#222634"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(10, 6)
            };

            var rowGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,190,190") };

            var nameStack = new StackPanel
            {
                Spacing = 1,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            nameStack.Children.Add(new TextBlock
            {
                Text = entry.DisplayName,
                FontSize = 12.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = ParseBrush("#F8FAFC"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            if (!string.IsNullOrWhiteSpace(entry.Description))
            {
                nameStack.Children.Add(new TextBlock
                {
                    Text = entry.Description,
                    FontSize = 10.5,
                    Foreground = ParseBrush("#94A3B8"),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
            }
            Grid.SetColumn(nameStack, 0);
            rowGrid.Children.Add(nameStack);

            bool capturingKbm = ReferenceEquals(_capturingEntry, entry) && !_capturingIsController;
            var kbmBtn = new Button
            {
                Classes = { "secondaryPillBtn" },
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
                Padding = new Thickness(8, 3),
                MinHeight = 32,
                Background = ParseBrush(capturingKbm ? "#172554" : "#181C28"),
                BorderBrush = ParseBrush(capturingKbm ? "#3B82F6" : "#2D3446"),
                Content = capturingKbm
                    ? new TextBlock
                    {
                        Text = "...",
                        FontSize = 14,
                        FontWeight = FontWeight.Bold,
                        Foreground = ParseBrush("#93C5FD"),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                    : XboxGlyphBuilder.BuildKbmBadge(entry.KbmBinding)
            };
            kbmBtn.Click += (_, _) =>
            {
                if (_capturingEntry is not null) return;
                BeginCaptureBinding(entry, isController: false, kbmBtn);
            };
            Grid.SetColumn(kbmBtn, 1);
            rowGrid.Children.Add(kbmBtn);

            bool capturingCtrl = ReferenceEquals(_capturingEntry, entry) && _capturingIsController;
            var ctrlBtn = new Button
            {
                Classes = { "secondaryPillBtn" },
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
                Padding = new Thickness(8, 3),
                MinHeight = 32,
                Background = ParseBrush(capturingCtrl ? "#172554" : "#181C28"),
                BorderBrush = ParseBrush(capturingCtrl ? "#3B82F6" : "#2D3446"),
                Content = capturingCtrl
                    ? new TextBlock
                    {
                        Text = "...",
                        FontSize = 14,
                        FontWeight = FontWeight.Bold,
                        Foreground = ParseBrush("#93C5FD"),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                    : XboxGlyphBuilder.BuildControllerBadge(entry.ControllerBinding)
            };
            ctrlBtn.Click += (_, _) =>
            {
                if (_capturingEntry is not null) return;
                BeginCaptureBinding(entry, isController: true, ctrlBtn);
            };
            Grid.SetColumn(ctrlBtn, 2);
            rowGrid.Children.Add(ctrlBtn);

            rowBorder.Child = rowGrid;
            ActionBindingsRowsPanel.Children.Add(rowBorder);
        }
    }

    private void BeginCaptureBinding(ControlBindingEntry entry, bool isController, Button btn)
    {
        if (_capturingEntry is not null) return;

        _capturingEntry = entry;
        _capturingIsController = isController;
        _capturingButton = btn;
        _captureReadyForPointer = false;

        btn.Background = ParseBrush("#172554");
        btn.BorderBrush = ParseBrush("#3B82F6");
        btn.Opacity = 1.0;
        btn.Content = new TextBlock
        {
            Text = "...",
            FontSize = 14,
            FontWeight = FontWeight.Bold,
            Foreground = ParseBrush("#93C5FD"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        _captureTimeoutTimer.Stop();
        _captureTimeoutTimer.Start();

        if (isController)
        {
            CaptureXInputBaseline();
            _xinputPollTimer.Start();
        }
        else
        {
            _captureTopLevel = TopLevel.GetTopLevel(this);
            if (_captureTopLevel is not null)
            {
                _captureTopLevel.AddHandler(InputElement.KeyDownEvent, OnCaptureKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
                _captureTopLevel.AddHandler(InputElement.PointerPressedEvent, OnCapturePointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
                _captureTopLevel.AddHandler(InputElement.PointerWheelChangedEvent, OnCapturePointerWheelChanged, RoutingStrategies.Tunnel, handledEventsToo: true);
            }
            Dispatcher.UIThread.Post(() => _captureReadyForPointer = true, DispatcherPriority.Input);
        }
    }

    private void OnCaptureKeyDown(object? sender, KeyEventArgs e)
    {
        if (_capturingEntry is null || _capturingIsController) return;
        string? mapped = MapAvaloniaKeyToBinding(e.Key);
        if (mapped is null) return;
        e.Handled = true;
        CommitCapturedBinding(mapped);
    }

    private void OnCapturePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_capturingEntry is null || _capturingIsController || !_captureReadyForPointer) return;
        string? mapped = e.GetCurrentPoint(null).Properties.PointerUpdateKind switch
        {
            PointerUpdateKind.LeftButtonPressed => "Mouse Left",
            PointerUpdateKind.RightButtonPressed => "Mouse Right",
            PointerUpdateKind.MiddleButtonPressed => "Mouse Middle",
            PointerUpdateKind.XButton1Pressed => "Mouse 4",
            PointerUpdateKind.XButton2Pressed => "Mouse 5",
            _ => null
        };
        if (mapped is null) return;
        e.Handled = true;
        CommitCapturedBinding(mapped);
    }

    private void OnCapturePointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (_capturingEntry is null || _capturingIsController || !_captureReadyForPointer) return;
        if (Math.Abs(e.Delta.Y) < 0.05) return;
        e.Handled = true;
        CommitCapturedBinding(e.Delta.Y > 0 ? "Scroll Up" : "Scroll Down");
    }

    private void CaptureXInputBaseline()
    {
        _xinputPrevButtons = 0;
        _xinputPrevLt = false;
        _xinputPrevRt = false;
        _xinputPrevLxDir = 0;
        _xinputPrevLyDir = 0;
        _xinputPrevRxDir = 0;
        _xinputPrevRyDir = 0;
        if (OperatingSystem.IsLinux())
        {
            OpenLinuxJsDevices();
            return;
        }
        if (!OperatingSystem.IsWindows()) return;
        if (TryGetMergedXInput(out ushort btns, out byte lt, out byte rt, out short lx, out short ly, out short rx, out short ry))
        {
            _xinputPrevButtons = btns;
            _xinputPrevLt = lt >= 100;
            _xinputPrevRt = rt >= 100;
            _xinputPrevLxDir = Math.Abs((int)lx) >= 20000 ? Math.Sign(lx) : 0;
            _xinputPrevLyDir = Math.Abs((int)ly) >= 20000 ? Math.Sign(ly) : 0;
            _xinputPrevRxDir = Math.Abs((int)rx) >= 20000 ? Math.Sign(rx) : 0;
            _xinputPrevRyDir = Math.Abs((int)ry) >= 20000 ? Math.Sign(ry) : 0;
        }
    }

    private void PollControllerCapture()
    {
        if (_capturingEntry is null || !_capturingIsController) return;
        if (OperatingSystem.IsLinux())
        {
            PollLinuxControllerCapture();
            return;
        }
        if (!OperatingSystem.IsWindows()) return;
        if (!TryGetMergedXInput(out ushort btns, out byte lt, out byte rt, out short lx, out short ly, out short rx, out short ry))
        {
            return;
        }

        ushort newlyPressed = (ushort)(btns & ~_xinputPrevButtons);
        _xinputPrevButtons = btns;

        string? matched = null;
        if ((newlyPressed & 0x1000) != 0) matched = "A";
        else if ((newlyPressed & 0x2000) != 0) matched = "B";
        else if ((newlyPressed & 0x4000) != 0) matched = "X";
        else if ((newlyPressed & 0x8000) != 0) matched = "Y";
        else if ((newlyPressed & 0x0100) != 0) matched = "LB";
        else if ((newlyPressed & 0x0200) != 0) matched = "RB";
        else if ((newlyPressed & 0x0040) != 0) matched = "LS Click";
        else if ((newlyPressed & 0x0080) != 0) matched = "RS Click";
        else if ((newlyPressed & 0x0010) != 0) matched = "Start";
        else if ((newlyPressed & 0x0020) != 0) matched = "Back / View";
        else if ((newlyPressed & 0x0001) != 0) matched = "D-Pad Up";
        else if ((newlyPressed & 0x0002) != 0) matched = "D-Pad Down";
        else if ((newlyPressed & 0x0004) != 0) matched = "D-Pad Left";
        else if ((newlyPressed & 0x0008) != 0) matched = "D-Pad Right";

        bool ltNow = lt >= 100;
        bool rtNow = rt >= 100;
        if (matched is null && ltNow && !_xinputPrevLt) matched = "LT";
        if (matched is null && rtNow && !_xinputPrevRt) matched = "RT";
        _xinputPrevLt = ltNow;
        _xinputPrevRt = rtNow;

        int lxDir = Math.Abs((int)lx) >= 20000 ? Math.Sign(lx) : 0;
        int lyDir = Math.Abs((int)ly) >= 20000 ? Math.Sign(ly) : 0;
        int rxDir = Math.Abs((int)rx) >= 20000 ? Math.Sign(rx) : 0;
        int ryDir = Math.Abs((int)ry) >= 20000 ? Math.Sign(ry) : 0;

        if (matched is null && lyDir != 0 && lyDir != _xinputPrevLyDir)
            matched = lyDir > 0 ? "Left Stick Up" : "Left Stick Down";
        if (matched is null && lxDir != 0 && lxDir != _xinputPrevLxDir)
            matched = lxDir > 0 ? "Left Stick Right" : "Left Stick Left";
        if (matched is null && ryDir != 0 && ryDir != _xinputPrevRyDir)
            matched = ryDir > 0 ? "Right Stick Up" : "Right Stick Down";
        if (matched is null && rxDir != 0 && rxDir != _xinputPrevRxDir)
            matched = rxDir > 0 ? "Right Stick Right" : "Right Stick Left";

        _xinputPrevLxDir = lxDir;
        _xinputPrevLyDir = lyDir;
        _xinputPrevRxDir = rxDir;
        _xinputPrevRyDir = ryDir;

        if (matched is not null)
        {
            CommitCapturedBinding(matched);
        }
    }

    private void CommitCapturedBinding(string boundValue)
    {
        if (_capturingEntry is null) return;
        ControlBindingEntry entry = _capturingEntry;
        bool isController = _capturingIsController;

        if (isController)
        {
            entry.ControllerBinding = boundValue;
            entry.DefaultController = boundValue;
        }
        else
        {
            entry.KbmBinding = boundValue;
            entry.DefaultKbm = boundValue;
        }

        if (_controlsConfig is not null)
        {
            _controlsConfig.Customized = true;
        }

        _controlsDirty = true;
        _controlsJustUpdated = false;
        StopCaptureOnly();
        bool prevLoading = _loadingUi;
        _loadingUi = true;
        try { PopulateControlsUi(); }
        finally { _loadingUi = prevLoading; }

        UpdateControlsActionUi();
    }

    private void UpdateControlsActionUi()
    {
        if (ControlsUpdateStatusText is null || UpdateControlsBtn is null) return;
        if (_controlsDirty)
        {
            ControlsUpdateStatusText.Text = "Unsaved default control changes — click Update Controls to apply locally.";
            ControlsUpdateStatusText.Foreground = ParseBrush("#FCD34D");
            UpdateControlsBtn.Content = "Update Controls •";
            UpdateControlsBtn.Background = ParseBrush("#2563EB");
            UpdateControlsBtn.BorderBrush = ParseBrush("#60A5FA");
            UpdateControlsBtn.Foreground = ParseBrush("#FFFFFF");
        }
        else if (_controlsJustUpdated)
        {
            ControlsUpdateStatusText.Text = "Default controls updated locally ✓ — ships to Golem on the next GitHub release.";
            ControlsUpdateStatusText.Foreground = ParseBrush("#6EE7B7");
            UpdateControlsBtn.Content = "Update Controls";
            UpdateControlsBtn.Background = ParseBrush("#065F46");
            UpdateControlsBtn.BorderBrush = ParseBrush("#10B981");
            UpdateControlsBtn.Foreground = ParseBrush("#D1FAE5");
        }
        else
        {
            ControlsUpdateStatusText.Text = "Canonical default controls — updates apply to local builds here and ship to Golem on the next release.";
            ControlsUpdateStatusText.Foreground = ParseBrush("#94A3B8");
            UpdateControlsBtn.Content = "Update Controls";
            UpdateControlsBtn.Background = ParseBrush("#1E293B");
            UpdateControlsBtn.BorderBrush = ParseBrush("#334155");
            UpdateControlsBtn.Foreground = ParseBrush("#E2E8F0");
        }
    }

    private void OnUpdateControlsClicked(object? sender, RoutedEventArgs e)
    {
        if (_controlsConfig is null) return;
        string? settingsPath = _report.SettingsJsonPath;
        if (string.IsNullOrWhiteSpace(settingsPath) || string.IsNullOrWhiteSpace(_report.PortDir) || !Directory.Exists(_report.PortDir))
        {
            return;
        }

        foreach (ControlBindingEntry entry in _controlsConfig.Bindings)
        {
            entry.DefaultKbm = string.IsNullOrWhiteSpace(entry.KbmBinding) ? "Unbound" : entry.KbmBinding.Trim();
            entry.DefaultController = string.IsNullOrWhiteSpace(entry.ControllerBinding) ? "Unbound" : entry.ControllerBinding.Trim();
        }
        _controlsConfig.Customized = false;

        string canonicalPath = Path.Combine(Path.GetDirectoryName(settingsPath)!, "default_controls.json");
        PortControlsTranslator.SaveDefaultControlsFile(canonicalPath, _controlsConfig);
        SaveSettingsToDisk(explicitSave: true, includeControls: true);

        _controlsDirty = false;
        _controlsJustUpdated = true;
        UpdateControlsActionUi();
    }

    private void CancelActiveCapture()
    {
        if (_capturingEntry is null) return;
        StopCaptureOnly();
        if (ActionBindingsRowsPanel is not null)
        {
            bool prevLoading = _loadingUi;
            _loadingUi = true;
            try { PopulateControlsUi(); }
            finally { _loadingUi = prevLoading; }
        }
    }

    private void StopCaptureOnly()
    {
        _captureTimeoutTimer.Stop();
        _xinputPollTimer.Stop();
        if (_captureTopLevel is not null)
        {
            _captureTopLevel.RemoveHandler(InputElement.KeyDownEvent, OnCaptureKeyDown);
            _captureTopLevel.RemoveHandler(InputElement.PointerPressedEvent, OnCapturePointerPressed);
            _captureTopLevel.RemoveHandler(InputElement.PointerWheelChangedEvent, OnCapturePointerWheelChanged);
            _captureTopLevel = null;
        }
        CloseLinuxJsDevices();
        _capturingEntry = null;
        _capturingButton = null;
        _captureReadyForPointer = false;
    }

    private void PollLinuxControllerCapture()
    {
        if (_linuxJsFds.Count == 0) return;
        byte[] buf = new byte[8];
        foreach (int fd in _linuxJsFds)
        {
            while (true)
            {
                nint n;
                try { n = LinuxRead(fd, buf, 8); }
                catch { break; }
                if (n != 8) break;

                short val = BitConverter.ToInt16(buf, 4);
                byte rawType = buf[6];
                byte num = buf[7];
                if ((rawType & 0x80) != 0) continue; // JS_EVENT_INIT
                byte evType = (byte)(rawType & 0x7F);

                string? matched = null;
                if (evType == 1 && val == 1)
                {
                    matched = num switch
                    {
                        0 => "A",
                        1 => "B",
                        2 => "X",
                        3 => "Y",
                        4 => "LB",
                        5 => "RB",
                        6 => "Back / View",
                        7 => "Start",
                        9 => "LS Click",
                        10 => "RS Click",
                        _ => null
                    };
                }
                else if (evType == 2)
                {
                    short prev = _linuxJsAxes.TryGetValue((fd, num), out short pv) ? pv : (short)0;
                    _linuxJsAxes[(fd, num)] = val;
                    if (num == 2 && val > 10000 && prev <= 10000) matched = "LT";
                    else if (num == 5 && val > 10000 && prev <= 10000) matched = "RT";
                    else if (num == 6 && val < -16000 && prev >= -16000) matched = "D-Pad Left";
                    else if (num == 6 && val > 16000 && prev <= 16000) matched = "D-Pad Right";
                    else if (num == 7 && val < -16000 && prev >= -16000) matched = "D-Pad Up";
                    else if (num == 7 && val > 16000 && prev <= 16000) matched = "D-Pad Down";
                    else if (num == 0 && Math.Abs((int)val) >= 20000 && Math.Abs((int)prev) < 20000)
                        matched = val > 0 ? "Left Stick Right" : "Left Stick Left";
                    else if (num == 1 && Math.Abs((int)val) >= 20000 && Math.Abs((int)prev) < 20000)
                        matched = val < 0 ? "Left Stick Up" : "Left Stick Down";
                    else if (num == 3 && Math.Abs((int)val) >= 20000 && Math.Abs((int)prev) < 20000)
                        matched = val > 0 ? "Right Stick Right" : "Right Stick Left";
                    else if (num == 4 && Math.Abs((int)val) >= 20000 && Math.Abs((int)prev) < 20000)
                        matched = val < 0 ? "Right Stick Up" : "Right Stick Down";
                }

                if (matched is not null)
                {
                    CommitCapturedBinding(matched);
                    return;
                }
            }
        }
    }

    private static string? MapAvaloniaKeyToBinding(Key key)
    {
        if (key is >= Key.A and <= Key.Z)
        {
            return ((char)('A' + (key - Key.A))).ToString();
        }
        if (key is >= Key.D0 and <= Key.D9)
        {
            return ((char)('0' + (key - Key.D0))).ToString();
        }
        if (key is >= Key.F1 and <= Key.F12)
        {
            return $"F{(int)(key - Key.F1) + 1}";
        }
        return key switch
        {
            Key.Space => "Space",
            Key.LeftShift => "Left Shift",
            Key.RightShift => "Right Shift",
            Key.LeftCtrl => "Left Ctrl",
            Key.RightCtrl => "Right Ctrl",
            Key.LeftAlt => "Left Alt",
            Key.RightAlt => "Right Alt",
            Key.Tab => "Tab",
            Key.Enter or Key.Return => "Enter",
            Key.Escape => "Escape",
            Key.Back => "Backspace",
            Key.Up => "Up",
            Key.Down => "Down",
            Key.Left => "Left",
            Key.Right => "Right",
            _ => null
        };
    }

    private static bool TryGetMergedXInput(
        out ushort buttons,
        out byte lt,
        out byte rt,
        out short lx,
        out short ly,
        out short rx,
        out short ry)
    {
        buttons = 0;
        lt = 0;
        rt = 0;
        lx = 0;
        ly = 0;
        rx = 0;
        ry = 0;
        bool any = false;

        for (uint slot = 0; slot < 4; slot++)
        {
            if (!TryGetXInputState(slot, out XInputState st)) continue;
            any = true;
            buttons |= st.Gamepad.Buttons;
            if (st.Gamepad.LeftTrigger > lt) lt = st.Gamepad.LeftTrigger;
            if (st.Gamepad.RightTrigger > rt) rt = st.Gamepad.RightTrigger;
            if (Math.Abs((int)st.Gamepad.ThumbLX) > Math.Abs((int)lx)) lx = st.Gamepad.ThumbLX;
            if (Math.Abs((int)st.Gamepad.ThumbLY) > Math.Abs((int)ly)) ly = st.Gamepad.ThumbLY;
            if (Math.Abs((int)st.Gamepad.ThumbRX) > Math.Abs((int)rx)) rx = st.Gamepad.ThumbRX;
            if (Math.Abs((int)st.Gamepad.ThumbRY) > Math.Abs((int)ry)) ry = st.Gamepad.ThumbRY;
        }
        return any;
    }

    private static bool TryGetXInputState(uint userIndex, out XInputState state)
    {
        try
        {
            return XInputGetState14(userIndex, out state) == 0;
        }
        catch
        {
            try
            {
                return XInputGetState910(userIndex, out state) == 0;
            }
            catch
            {
                state = default;
                return false;
            }
        }
    }

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern uint XInputGetState14(uint dwUserIndex, out XInputState pState);

    [DllImport("xinput9_1_0.dll", EntryPoint = "XInputGetState")]
    private static extern uint XInputGetState910(uint dwUserIndex, out XInputState pState);

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputGamepad
    {
        public ushort Buttons;
        public byte LeftTrigger;
        public byte RightTrigger;
        public short ThumbLX;
        public short ThumbLY;
        public short ThumbRX;
        public short ThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputState
    {
        public uint PacketNumber;
        public XInputGamepad Gamepad;
    }

    private void RebuildResolutionOptions(bool widescreen, int preserveIndex)
    {
        var items = new List<string>(ResolutionTiers.Length + 1);
        foreach (ResPreset p in ResolutionTiers)
        {
            items.Add(widescreen ? p.Label16x9 : p.Label4x3);
        }
        items.Add("Custom");
        RenderResCombo.ItemsSource = items;
        RenderResCombo.SelectedIndex = Math.Clamp(preserveIndex, 0, CustomResIndex);
        UpdateCustomResVisibility();
    }

    private void UpdateCustomResVisibility()
    {
        CustomResPanel.IsVisible = RenderResCombo.SelectedIndex == CustomResIndex;
    }

    private void OnWidescreenToggled(object? sender, RoutedEventArgs e)
    {
        if (_loadingUi) return;
        int currentIdx = RenderResCombo.SelectedIndex;
        bool wide = WidescreenCheck.IsChecked == true;
        _loadingUi = true;
        RebuildResolutionOptions(wide, currentIdx < 0 ? 0 : currentIdx);
        _loadingUi = false;
        SaveSettingsToDisk();
    }

    private void OnRenderResChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (CustomResPanel is null) return;
        UpdateCustomResVisibility();
        if (!_loadingUi) SaveSettingsToDisk();
    }

    private void OnComboAutoSave(object? sender, SelectionChangedEventArgs e)
    {
        if (!_loadingUi) SaveSettingsToDisk();
    }

    private void OnToggleAutoSave(object? sender, RoutedEventArgs e)
    {
        if (!_loadingUi) SaveSettingsToDisk();
    }

    private void OnCustomResTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (!_loadingUi) ScheduleAutoSave();
    }

    private void ScheduleAutoSave()
    {
        _autoSaveTimer.Stop();
        _autoSaveTimer.Start();
    }

    private void BindReportHeaderAndWiring()
    {
        bool isPc = string.Equals(_snapshot?.PlatformId, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase);
        string? exePath = ResolveLaunchableExePath(_snapshot, _report);
        bool hasExe = exePath is not null;

        if (isPc)
        {
            _isPortReadyToLaunch = true;
            _portBadgeText = "VANILLA";
            _canLaunchPort = hasExe;
            _headerProgressVisible = true;
            _headerProgressLabel = "VANILLA PC LAUNCHER";
            _headerProgressValue = hasExe
                ? $"{Path.GetFileName(exePath)} · Ready to launch"
                : "Executable not found";
            _headerProgressColorHex = hasExe ? "#4ADE80" : "#F59E0B";
            _headerProgressPercent = hasExe ? 100.0 : 0.0;

            HybridPrepBanner.IsVisible = false;
            HeaderProgressChanged?.Invoke();
            return;
        }
        else
        {
            double pct = _report.PortPercent;
            _isPortReadyToLaunch = pct >= 99.95 && hasExe;
            _portBadgeText = _isPortReadyToLaunch ? "READY" : $"{pct:0}%";
            _canLaunchPort = true;

            string colorHex = pct >= 90 ? "#10B981" : pct >= 50 ? "#38BDF8" : "#F59E0B";
            _headerProgressVisible = true;
            _headerProgressLabel = "PC PORT CODEBASE WIRING";
            _headerProgressValue = $"{pct:0.0}% ({_report.WiredCount} of {_report.TotalCount} hooks wired)";
            _headerProgressColorHex = colorHex;
            _headerProgressPercent = pct;
            HeaderProgressChanged?.Invoke();
        }

        bool noNativePort = _report.PortName == "None" && !isPc;
        HybridPrepBanner.IsVisible = noNativePort;
        if (noNativePort)
        {
            MetricCard? portCard = _snapshot.HeroCards.LastOrDefault();
            string prepStatus = portCard is not null
                ? $"{portCard.Title}: {portCard.Value} — {portCard.Subtitle} ({portCard.SecondarySubtitle})"
                : "No PC port repository initialized yet — finish Clean C (Stage 3) and Oracle Verify (Stage 4) before starting the native PC port.";
            HybridPrepDetail.Text = prepStatus;
        }

        WiringRowsPanel.Children.Clear();
        if (_report.Capabilities.Count == 0)
        {
            WiringRowsPanel.Children.Add(new TextBlock
            {
                Text = "No native PC port hooks audited yet for this platform/title.",
                FontSize = 12,
                Foreground = ParseBrush("#94A3B8"),
                Margin = new Thickness(6, 12)
            });
            return;
        }

        var rowLine = ParseBrush("#1E222D");
        var altBg = ParseBrush("#101219");
        for (int i = 0; i < _report.Capabilities.Count; i++)
        {
            PortCapabilityItem item = _report.Capabilities[i];
            var rowGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("84,248,*,88") };

            var tbCat = new TextBlock { Text = item.Category, FontSize = 10.5, Foreground = ParseBrush("#64748B"), VerticalAlignment = VerticalAlignment.Center };
            var tbName = new TextBlock { Text = item.Name, FontSize = 11.5, FontWeight = FontWeight.SemiBold, Foreground = ParseBrush("#E2E8F0"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 8, 0) };
            var tbDetail = new TextBlock { Text = item.IsWired ? item.Detail : item.NeedsWhat, FontSize = 11, Foreground = ParseBrush(item.IsWired ? "#94A3B8" : "#FCD34D"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 8, 0) };
            var pill = new Border
            {
                Background = ParseBrush(item.IsWired ? "#064E3B" : "#271A0C"),
                BorderBrush = ParseBrush(item.IsWired ? "#059669" : "#B45309"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(7, 2),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = item.IsWired ? "Wired" : "Needs Hook",
                    FontSize = 10,
                    FontWeight = FontWeight.Bold,
                    Foreground = ParseBrush(item.IsWired ? "#6EE7B7" : "#FCD34D")
                }
            };

            Grid.SetColumn(tbCat, 0);
            Grid.SetColumn(tbName, 1);
            Grid.SetColumn(tbDetail, 2);
            Grid.SetColumn(pill, 3);
            rowGrid.Children.Add(tbCat);
            rowGrid.Children.Add(tbName);
            rowGrid.Children.Add(tbDetail);
            rowGrid.Children.Add(pill);

            WiringRowsPanel.Children.Add(new Border
            {
                Background = i % 2 == 1 ? altBg : Brushes.Transparent,
                BorderBrush = rowLine,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(6, 5),
                Child = rowGrid
            });
        }
    }

    private void LoadSettingsJsonIntoUi()
    {
        int gen = ++_loadUiGen;
        _loadingUi = true;
        try
        {
            string? path = _report.SettingsJsonPath;
            bool exists = !string.IsNullOrEmpty(path) && File.Exists(path);

            JsonObject root = exists
                ? (JsonNode.Parse(File.ReadAllText(path!)) as JsonObject ?? new JsonObject())
                : new JsonObject();
            JsonObject disp = root["display"] as JsonObject ?? new JsonObject();
            JsonObject audio = root["audio"] as JsonObject ?? new JsonObject();
            JsonObject ctrl = root["controls"] as JsonObject ?? new JsonObject();

            string apiVal = GetStr(disp, "api", "vulkan").ToLowerInvariant();
            GraphicsApiCombo.SelectedItem = apiVal switch
            {
                "auto" => "Auto (Best Available)",
                "d3d12" => "Direct3D 12",
                _ => "Vulkan (Recommended)"
            };

            string dispMode = GetStr(disp, "display_mode", "");
            if (string.IsNullOrEmpty(dispMode))
            {
                dispMode = disp["fullscreen"] is not null
                    ? (GetBool(disp, "fullscreen", true) ? "borderless" : "windowed")
                    : "borderless";
            }
            DisplayModeCombo.SelectedItem = dispMode.ToLowerInvariant() switch
            {
                "borderless" => "Borderless Windowed",
                "fullscreen" => "Fullscreen",
                _ => "Windowed"
            };

            bool widescreen = GetBool(disp, "widescreen", false);
            WidescreenCheck.IsChecked = widescreen;

            int rw = disp["render_width"] is not null ? GetInt(disp, "render_width", 0) : GetInt(disp, "window_width", 0);
            int rh = disp["render_height"] is not null ? GetInt(disp, "render_height", 0) : GetInt(disp, "window_height", 0);

            int matchedIdx = MatchResolutionPresetIndex(rw, rh, widescreen);
            RebuildResolutionOptions(widescreen, matchedIdx);
            if (matchedIdx == CustomResIndex)
            {
                CustomWidthBox.Text = rw > 0 ? rw.ToString() : "";
                CustomHeightBox.Text = rh > 0 ? rh.ToString() : "";
            }
            else
            {
                CustomWidthBox.Text = "";
                CustomHeightBox.Text = "";
            }

            VsyncCheck.IsChecked = GetBool(disp, "vsync", true);

            string fpsRaw = GetNodeAsString(disp["frame_rate"], "native").ToLowerInvariant();
            FpsCombo.SelectedItem = fpsRaw switch
            {
                "30" or "60" or "120" or "240" => fpsRaw,
                _ => "Native"
            };

            int msaa = GetInt(disp, "native_msaa", 1);
            MsaaCombo.SelectedItem = msaa switch
            {
                2 => "2x",
                4 => "4x",
                8 => "8x",
                _ => "Off (1x)"
            };

            string scaling = GetStr(disp, "scaling", "smooth").ToLowerInvariant();
            ScalingCombo.SelectedItem = scaling == "sharp" ? "Sharp (Nearest)" : "Smooth (Bilinear)";

            SharpenSlider.Value = Math.Clamp(GetDouble(disp, "sharpen", 0.0) * 100.0, 0.0, 100.0);

            VolumeSlider.Value = Math.Clamp(GetInt(audio, "volume", 100), 0, 100);
            MuteCheck.IsChecked = GetBool(audio, "mute", false);

            _controlsDirty = false;
            _controlsJustUpdated = false;
            string? canonicalPath = !string.IsNullOrWhiteSpace(path)
                ? Path.Combine(Path.GetDirectoryName(path)!, "default_controls.json")
                : null;
            _controlsConfig = PortControlsTranslator.LoadDefaultControlsFile(
                    canonicalPath,
                    _snapshot?.Title ?? "",
                    _snapshot?.PlatformId ?? "")
                ?? PortControlsTranslator.LoadFromControlsNode(
                    ctrl,
                    _snapshot?.Title ?? "",
                    _snapshot?.PlatformId ?? "");
            PopulateControlsUi();
            UpdateControlsActionUi();

            PopulateGameSpecificSettings(root);
        }
        catch
        {
        }
        finally
        {
            UpdateSliderLabels();
            Dispatcher.UIThread.Post(() =>
            {
                if (_loadUiGen == gen)
                {
                    _loadingUi = false;
                }
            }, DispatcherPriority.Background);
        }
    }

    private void PopulateGameSpecificSettings(JsonObject root)
    {
        _gameSpecificEditors.Clear();
        if (GameSettingsRowsPanel is null || GameSettingsTabItem is null) return;
        GameSettingsRowsPanel.Children.Clear();

        var groups = new List<(string GroupTitle, string? Section, List<(string Key, JsonValue Val)> Entries)>();

        var rootScalars = new List<(string Key, JsonValue Val)>();
        foreach (KeyValuePair<string, JsonNode?> kv in root)
        {
            if (kv.Value is JsonValue scalar && !BaselineSettingKeys.Contains(kv.Key))
            {
                rootScalars.Add((kv.Key, scalar));
            }
        }
        if (rootScalars.Count > 0)
        {
            groups.Add(("GENERAL", null, rootScalars));
        }

        foreach (KeyValuePair<string, JsonNode?> kv in root)
        {
            if (kv.Value is not JsonObject subObj) continue;
            string secName = kv.Key;
            var secScalars = new List<(string Key, JsonValue Val)>();
            foreach (KeyValuePair<string, JsonNode?> subKv in subObj)
            {
                if (subKv.Value is not JsonValue scalar) continue;
                string qualified = $"{secName}.{subKv.Key}";
                if (BaselineSettingKeys.Contains(qualified)) continue;
                secScalars.Add((subKv.Key, scalar));
            }
            if (secScalars.Count > 0)
            {
                string title = secName.ToLowerInvariant() switch
                {
                    "display" => "DISPLAY (GAME-SPECIFIC)",
                    "controls" => "CONTROLS (GAME-SPECIFIC)",
                    _ => secName.ToUpperInvariant()
                };
                groups.Add((title, secName, secScalars));
            }
        }

        int totalCount = groups.Sum(g => g.Entries.Count);
        GameSettingsTabItem.Header = "Advanced";

        if (totalCount == 0)
        {
            string gameTitle = _snapshot?.Title ?? "this game";
            GameSettingsRowsPanel.Children.Add(new Border
            {
                Background = ParseBrush("#0D1017"),
                BorderBrush = ParseBrush("#252834"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(14, 12),
                Child = new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = $"No extra game-specific settings in {gameTitle}",
                            FontSize = 12.5,
                            FontWeight = FontWeight.Bold,
                            Foreground = ParseBrush("#F8FAFC")
                        },
                        new TextBlock
                        {
                            Text = "All baseline Display, Audio, and Controls options save automatically for this game. Any extra game-specific keys will appear here automatically.",
                            FontSize = 11.5,
                            Foreground = ParseBrush("#94A3B8"),
                            TextWrapping = TextWrapping.Wrap
                        }
                    }
                }
            });
            return;
        }

        foreach ((string groupTitle, string? section, List<(string Key, JsonValue Val)> entries) in groups)
        {
            var cardStack = new StackPanel { Spacing = 8 };
            cardStack.Children.Add(new TextBlock
            {
                Text = groupTitle,
                FontSize = 10,
                FontWeight = FontWeight.Bold,
                Foreground = ParseBrush("#64748B"),
                LetterSpacing = 0.5
            });

            foreach ((string key, JsonValue val) in entries)
            {
                cardStack.Children.Add(BuildGameSpecificRow(section, key, val));
            }

            GameSettingsRowsPanel.Children.Add(new Border
            {
                Background = ParseBrush("#0D1017"),
                BorderBrush = ParseBrush("#252834"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 10),
                Child = cardStack
            });
        }
    }

    private Control BuildGameSpecificRow(string? section, string key, JsonValue val)
    {
        JsonValueKind kind = val.GetValueKind();
        string rawText = val.ToString();
        bool isInteger = kind == JsonValueKind.Number
            && val.TryGetValue(out long _)
            && !rawText.Contains('.', StringComparison.Ordinal);

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("240,*"),
            VerticalAlignment = VerticalAlignment.Center
        };

        var labelStack = new StackPanel
        {
            Spacing = 1,
            Margin = new Thickness(0, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        labelStack.Children.Add(new TextBlock
        {
            Text = FormatSettingLabel(key),
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = ParseBrush("#E2E8F0")
        });
        labelStack.Children.Add(new TextBlock
        {
            Text = string.IsNullOrEmpty(section) ? key : $"{section}.{key}",
            FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
            FontSize = 10,
            Foreground = ParseBrush("#64748B")
        });
        Grid.SetColumn(labelStack, 0);
        grid.Children.Add(labelStack);

        Func<JsonNode?> reader;
        if (kind is JsonValueKind.True or JsonValueKind.False)
        {
            bool initial = kind == JsonValueKind.True;
            var cb = new CheckBox
            {
                IsChecked = initial,
                Content = initial ? "Enabled" : "Disabled",
                Foreground = ParseBrush("#E2E8F0"),
                VerticalAlignment = VerticalAlignment.Center
            };
            cb.IsCheckedChanged += (_, _) =>
            {
                cb.Content = cb.IsChecked == true ? "Enabled" : "Disabled";
                if (!_loadingUi) SaveSettingsToDisk();
            };
            reader = () => JsonValue.Create(cb.IsChecked == true);
            Grid.SetColumn(cb, 1);
            grid.Children.Add(cb);
        }
        else if (kind == JsonValueKind.Number)
        {
            string formattedNum = isInteger && val.TryGetValue(out long lv)
                ? lv.ToString(CultureInfo.InvariantCulture)
                : (val.TryGetValue(out double dv) ? dv.ToString("0.####", CultureInfo.InvariantCulture) : rawText);
            var numBox = new TextBox
            {
                Text = formattedNum,
                Width = 150,
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = ParseBrush("#13151D"),
                Foreground = ParseBrush("#F8FAFC"),
                BorderBrush = ParseBrush("#272A35"),
                CornerRadius = new CornerRadius(5),
                FontSize = 12,
                Padding = new Thickness(8, 5),
                MinHeight = 29
            };
            string lastText = formattedNum;
            numBox.TextChanged += (_, _) =>
            {
                string cur = numBox.Text ?? "";
                if (string.Equals(cur, lastText, StringComparison.Ordinal)) return;
                lastText = cur;
                if (!_loadingUi) ScheduleAutoSave();
            };
            reader = () =>
            {
                string txt = (numBox.Text ?? "").Trim();
                if (isInteger && long.TryParse(txt, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedInt))
                {
                    return JsonValue.Create(parsedInt);
                }
                if (double.TryParse(txt, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedDouble))
                {
                    return JsonValue.Create(parsedDouble);
                }
                return null;
            };
            Grid.SetColumn(numBox, 1);
            grid.Children.Add(numBox);
        }
        else
        {
            string strVal = val.TryGetValue(out string? s) && s is not null ? s : rawText.Trim('"');
            var tb = new TextBox
            {
                Text = strVal,
                Width = 260,
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = ParseBrush("#13151D"),
                Foreground = ParseBrush("#F8FAFC"),
                BorderBrush = ParseBrush("#272A35"),
                CornerRadius = new CornerRadius(5),
                FontSize = 12,
                Padding = new Thickness(8, 5),
                MinHeight = 29
            };
            string lastText = strVal;
            tb.TextChanged += (_, _) =>
            {
                string cur = tb.Text ?? "";
                if (string.Equals(cur, lastText, StringComparison.Ordinal)) return;
                lastText = cur;
                if (!_loadingUi) ScheduleAutoSave();
            };
            reader = () => JsonValue.Create(tb.Text ?? "");
            Grid.SetColumn(tb, 1);
            grid.Children.Add(tb);
        }

        _gameSpecificEditors.Add(new GameSpecificEditor(section, key, kind, isInteger, reader));
        return grid;
    }

    private static string FormatSettingLabel(string key)
    {
        string[] parts = (key ?? "")
            .Split('_', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return key ?? "";
        for (int i = 0; i < parts.Length; i++)
        {
            string p = parts[i];
            if (UpperAcronyms.Contains(p))
            {
                parts[i] = p.ToUpperInvariant();
            }
            else
            {
                parts[i] = char.ToUpperInvariant(p[0]) + (p.Length > 1 ? p[1..] : "");
            }
        }
        return string.Join(" ", parts);
    }

    private static int MatchResolutionPresetIndex(int w, int h, bool widescreen)
    {
        if (w <= 0 && h <= 0) return 0;
        for (int i = 1; i < ResolutionTiers.Length; i++)
        {
            ResPreset p = ResolutionTiers[i];
            int pw = widescreen ? p.W16x9 : p.W4x3;
            int ph = widescreen ? p.H16x9 : p.H4x3;
            if (w == pw && h == ph) return i;
        }
        return CustomResIndex;
    }

    private void PopulateMemoryCardInfo()
    {
        McEntriesPanel.Children.Clear();
        if (McSaveTransferStatusText is not null)
        {
            McSaveTransferStatusText.Text = "";
            McSaveTransferStatusText.IsVisible = false;
        }
        string? mcDir = _report.MemcardDir;
        bool hasMc = !string.IsNullOrEmpty(mcDir) && Directory.Exists(mcDir);
        bool hasSaveFiles = hasMc && Directory.EnumerateFiles(mcDir!, "*", SearchOption.AllDirectories).Any();
        OpenMcFolderBtn.IsEnabled = hasMc;
        OpenMcFolderBtn.Opacity = hasMc ? 1.0 : 0.45;
        if (McSendSavesBtn is not null)
        {
            McSendSavesBtn.IsEnabled = hasSaveFiles;
            McSendSavesBtn.Opacity = hasSaveFiles ? 1.0 : 0.45;
        }

        long totalBytes = 0;
        var rows = new List<string>();
        if (hasMc)
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(mcDir!).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                string name = Path.GetFileName(entry);
                if (name.StartsWith("_pcsx2_", StringComparison.OrdinalIgnoreCase)) continue;
                if (Directory.Exists(entry))
                {
                    long dirBytes = Directory.EnumerateFiles(entry, "*", SearchOption.AllDirectories).Sum(SafeLen);
                    int files = Directory.EnumerateFiles(entry, "*", SearchOption.AllDirectories).Count();
                    totalBytes += dirBytes;
                    rows.Add($"[DIR ]  {name,-26}  {files,2} files   {dirBytes / 1024.0:0.0} KB");
                }
                else
                {
                    long len = SafeLen(entry);
                    totalBytes += len;
                    rows.Add($"[FILE]  {name,-26}            {len / 1024.0:0.0} KB");
                }
            }
        }

        bool isPc = string.Equals(_snapshot?.PlatformId, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase);
        bool isN64 = string.Equals(_snapshot?.PlatformId, PlatformIds.N64, StringComparison.OrdinalIgnoreCase);
        double maxKb = isN64 ? 128.0 : 8000.0;
        double usedKb = totalBytes / 1024.0;
        double usedPct = Math.Clamp(100.0 * usedKb / maxKb, 0.0, 100.0);
        if (isPc)
        {
            McSummaryTitle.Text = "PC Game Saves (Managed In-Game)";
            McSummaryDetail.Text = "Native PC titles manage save files in their own save or portable User Data folder.";
        }
        else
        {
            McSummaryTitle.Text = isN64
                ? "N64 EEPROM & Controller Pak (userdata/memcard)"
                : "8 MB Folder Memory Card (userdata/memcard)";
            McSummaryDetail.Text = hasMc
                ? (isN64
                    ? $"{usedPct:0.0}% allocated ({usedKb:0.0} KB / EEPROM + Controller Pak)"
                    : $"{usedPct:0.0}% allocated ({usedKb:0.0} KB / 8,000 KB PS2 card)")
                : "Memcard folder not initialized yet (launches create userdata/memcard automatically)";
        }

        McBarHost.Children.Clear();
        McBarHost.Children.Add(BuildProgressBar(usedPct, ParseBrush("#10B981"), 6));

        QuickSaveStatusText.Text = ResolveQuickSaveStatus(_report.PortDir);

        if (rows.Count == 0)
        {
            McEntriesPanel.Children.Add(new TextBlock { Text = "No save data present on virtual card yet.", FontSize = 11.5, Foreground = ParseBrush("#64748B") });
        }
        else
        {
            var mono = new FontFamily("Cascadia Mono, Consolas, monospace");
            foreach (string line in rows)
            {
                McEntriesPanel.Children.Add(new TextBlock { Text = line, FontFamily = mono, FontSize = 11.5, Foreground = ParseBrush("#E2E8F0") });
            }
        }
    }

    private static string ResolveQuickSaveStatus(string? portDir)
    {
        if (string.IsNullOrEmpty(portDir)) return "Slot 1: Empty";
        DateTime? newest = null;
        foreach (string sub in new[] { "quicksaves", "savestates", "states" })
        {
            string dir = Path.Combine(portDir, "userdata", sub);
            if (!Directory.Exists(dir)) continue;
            try
            {
                foreach (string f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    DateTime wt = File.GetLastWriteTime(f);
                    if (newest is null || wt > newest.Value) newest = wt;
                }
            }
            catch { }
        }
        return newest.HasValue ? $"Slot 1: Saved ({newest.Value:yyyy-MM-dd HH:mm})" : "Slot 1: Empty";
    }

    private string? ResolveActivePortLogPath()
        => !string.IsNullOrWhiteSpace(_report.PortLogPath)
            ? _report.PortLogPath
            : PortLogService.ResolveLogPath(_report.PortDir ?? _snapshot?.PcPortDir);

    private void OnPortLogFileUpdated(string updatedPath)
    {
        Dispatcher.UIThread.Post(() =>
        {
            string? activePath = ResolveActivePortLogPath();
            if (string.IsNullOrWhiteSpace(activePath)) return;
            try
            {
                if (string.Equals(Path.GetFullPath(activePath), Path.GetFullPath(updatedPath), StringComparison.OrdinalIgnoreCase))
                {
                    PopulatePortLog();
                }
            }
            catch { }
        }, DispatcherPriority.Background);
    }

    private void OnMainTabSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(MainTabs?.SelectedItem, LogTabItem))
        {
            PopulatePortLog();
        }
        if (!_suppressTabSelectionEvent)
        {
            ActiveTabChanged?.Invoke();
        }
    }

    private void OnModsPrepareClicked(object? sender, RoutedEventArgs e)
        => ModsPrepareRequested?.Invoke();

    private void OnModsAddClicked(object? sender, RoutedEventArgs e)
        => ModsConnectRequested?.Invoke();

    private void PopulatePortLog()
    {
        if (PortLogViewerBox is null || PortLogMetaText is null || PortLogEmptyText is null)
        {
            return;
        }

        string? logPath = ResolveActivePortLogPath();
        if (string.IsNullOrWhiteSpace(logPath))
        {
            PortLogMetaText.Text = "0 B · Port folder not created yet";
            PortLogViewerBox.Text = "";
            PortLogEmptyText.IsVisible = true;
            if (OpenPortLogBtn is not null) OpenPortLogBtn.IsEnabled = false;
            if (ResetPortLogBtn is not null) ResetPortLogBtn.IsEnabled = false;
            return;
        }

        PortLogSnapshot snap = PortLogService.ReadLog(logPath);
        if (!snap.Exists || snap.SizeBytes == 0)
        {
            PortLogMetaText.Text = snap.Exists
                ? $"0 B · Cleared ({snap.LastModifiedLocal})"
                : "0 B · Empty (no sessions recorded yet)";
            PortLogViewerBox.Text = "";
            PortLogEmptyText.IsVisible = true;
            if (OpenPortLogBtn is not null) OpenPortLogBtn.IsEnabled = snap.Exists;
            if (ResetPortLogBtn is not null) ResetPortLogBtn.IsEnabled = false;
            return;
        }

        string truncNote = snap.Truncated ? " · Showing latest 256 KB" : "";
        PortLogMetaText.Text = $"{snap.SizeLabel} · {snap.LineCount:N0} line(s) · Updated {snap.LastModifiedLocal}{truncNote}";
        PortLogViewerBox.Text = snap.Content;
        PortLogEmptyText.IsVisible = string.IsNullOrWhiteSpace(snap.Content);
        if (OpenPortLogBtn is not null) OpenPortLogBtn.IsEnabled = true;
        if (ResetPortLogBtn is not null) ResetPortLogBtn.IsEnabled = true;
    }

    private void OnRefreshPortLogClicked(object? sender, RoutedEventArgs e)
        => PopulatePortLog();

    private void OnOpenPortLogFileClicked(object? sender, RoutedEventArgs e)
    {
        string? logPath = ResolveActivePortLogPath();
        if (string.IsNullOrWhiteSpace(logPath) || !File.Exists(logPath))
        {
            return;
        }
        PlatformShell.OpenFile(logPath);
    }

    private void OnResetPortLogClicked(object? sender, RoutedEventArgs e)
    {
        string? logPath = ResolveActivePortLogPath();
        if (string.IsNullOrWhiteSpace(logPath))
        {
            return;
        }
        PortLogService.ResetLog(logPath);
        PopulatePortLog();
        ShowActionFeedback("Log cleared");
    }

    private void OnSliderLabelUpdate(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_loadingUi)
        {
            UpdateSliderLabels();
            ScheduleAutoSave();
        }
    }

    private void UpdateSliderLabels()
    {
        if (SharpenValueText is null || VolumeValueText is null) return;
        SharpenValueText.Text = $"{SharpenSlider.Value / 100.0:0.00}";
        VolumeValueText.Text = $"{VolumeSlider.Value:0}%";
    }

    private void SaveSettingsToDisk(bool explicitSave = false, bool includeControls = false)
    {
        string? path = _report.SettingsJsonPath;
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(_report.PortDir) || !Directory.Exists(_report.PortDir))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            JsonObject root = File.Exists(path)
                ? (JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject())
                : new JsonObject { ["version"] = 8 };

            JsonObject disp = root["display"] as JsonObject ?? new JsonObject();
            JsonObject audio = root["audio"] as JsonObject ?? new JsonObject();
            JsonObject ctrl = root["controls"] as JsonObject ?? new JsonObject();
            JsonObject qs = root["quicksave"] as JsonObject ?? new JsonObject();
            root["display"] = disp;
            root["audio"] = audio;
            root["controls"] = ctrl;
            root["quicksave"] = qs;

            string modeVal = (DisplayModeCombo.SelectedItem?.ToString()) switch
            {
                "Borderless Windowed" => "borderless",
                "Fullscreen" => "fullscreen",
                _ => "windowed"
            };
            disp["display_mode"] = modeVal;
            disp["fullscreen"] = modeVal != "windowed";

            bool wide = WidescreenCheck.IsChecked == true;
            disp["widescreen"] = wide;

            int resIdx = RenderResCombo.SelectedIndex;
            int rw = 0;
            int rh = 0;
            if (resIdx > 0 && resIdx < ResolutionTiers.Length)
            {
                ResPreset p = ResolutionTiers[resIdx];
                rw = wide ? p.W16x9 : p.W4x3;
                rh = wide ? p.H16x9 : p.H4x3;
            }
            else if (resIdx == CustomResIndex)
            {
                if (int.TryParse(CustomWidthBox.Text?.Trim(), out int cw) && cw > 0) rw = cw;
                if (int.TryParse(CustomHeightBox.Text?.Trim(), out int ch) && ch > 0) rh = ch;
            }
            disp["render_width"] = rw;
            disp["render_height"] = rh;
            if (modeVal == "borderless")
            {
                disp["window_width"] = 0;
                disp["window_height"] = 0;
            }
            else
            {
                disp["window_width"] = rw;
                disp["window_height"] = rh;
            }
            if (string.Equals(_snapshot?.PlatformId, PlatformIds.N64, StringComparison.OrdinalIgnoreCase))
            {
                disp["api"] = (GraphicsApiCombo.SelectedItem?.ToString()) switch
                {
                    "Auto (Best Available)" => "auto",
                    "Direct3D 12" => "d3d12",
                    _ => "vulkan"
                };
                disp["internal_scale"] = rh > 0 ? Math.Clamp((rh + 120) / 240, 1, 4) : 4;
            }
            else
            {
                disp["native_scale"] = rh > 0 ? Math.Clamp((rh + 224) / 448, 1, 4) : 1;
            }
            disp["vsync"] = VsyncCheck.IsChecked == true;

            string fpsSel = FpsCombo.SelectedItem?.ToString() ?? "Native";
            disp["frame_rate"] = int.TryParse(fpsSel, out int fpsInt) ? fpsInt : "native";

            int msaaInt = (MsaaCombo.SelectedItem?.ToString()) switch
            {
                "2x" => 2,
                "4x" => 4,
                "8x" => 8,
                _ => 1
            };
            disp["native_msaa"] = msaaInt;

            disp["scaling"] = (ScalingCombo.SelectedItem?.ToString()) == "Sharp (Nearest)" ? "sharp" : "smooth";
            disp["sharpen"] = Math.Round(SharpenSlider.Value / 100.0, 2);

            audio["volume"] = (int)Math.Round(VolumeSlider.Value);
            audio["mute"] = MuteCheck.IsChecked == true;

            ctrl["input_api"] = "auto";
            ctrl["rumble"] = true;
            ctrl["deadzone"] = 0.15;
            ctrl["classic_controls"] = false;
            if (string.Equals(_snapshot?.PlatformId, PlatformIds.N64, StringComparison.OrdinalIgnoreCase))
            {
                if (ctrl["profile"] is null) ctrl["profile"] = "default";
                ctrl["swap_z_and_l"] = false;
                ctrl["swap_left_stick_and_dpad"] = false;
            }
            if (_controlsConfig is not null && (includeControls || ctrl["action_bindings"] is null))
            {
                PortControlsTranslator.WriteControlsToJsonObject(ctrl, _controlsConfig, writeLegacyPlatformBindings: false);
            }

            if (qs["save_key"] is null) qs["save_key"] = "F5";
            if (qs["load_key"] is null) qs["load_key"] = "F9";
            if (qs["slots"] is null) qs["slots"] = 1;

            foreach (GameSpecificEditor editor in _gameSpecificEditors)
            {
                JsonNode? nextNode = editor.ReadNode();
                if (nextNode is null) continue;
                if (string.IsNullOrEmpty(editor.Section))
                {
                    root[editor.Key] = nextNode;
                }
                else
                {
                    JsonObject targetSec = root[editor.Section] as JsonObject ?? new JsonObject();
                    root[editor.Section] = targetSec;
                    targetSec[editor.Key] = nextNode;
                }
            }

            var opts = new JsonSerializerOptions { WriteIndented = true };
            string nextJson = root.ToJsonString(opts) + "\n";
            string? prevJson = null;
            try
            {
                if (File.Exists(path))
                {
                    prevJson = File.ReadAllText(path);
                }
            }
            catch
            {
            }
            if (!explicitSave && string.Equals(prevJson, nextJson, StringComparison.Ordinal))
            {
                return;
            }
            File.WriteAllText(path, nextJson);
            LoadPortVersionUi();

            ShowActionFeedback(explicitSave && _snapshot is not null
                ? $"Saved to {_snapshot.Title} ✓"
                : "Saved");
            SettingsSaved?.Invoke();
        }
        catch
        {
        }
    }

    private void PopulatePcLaunchConfigUi()
    {
        if (PcLaunchExeCombo is null || PcLaunchArgsBox is null) return;
        bool prevLoading = _loadingUi;
        int gen = _loadUiGen;
        _loadingUi = true;
        try
        {
            string? installDir = _snapshot?.PcInstallDir;
            string? semanticDir = _snapshot?.SemanticDir ?? _snapshot?.GameDir;
            PcIntakeManifest? intake = !string.IsNullOrWhiteSpace(semanticDir)
                ? PcGameDeployService.TryReadIntakeManifest(semanticDir)
                : null;

            var candidates = new List<string>();
            void AddCandidate(string? relOrPath)
            {
                if (string.IsNullOrWhiteSpace(relOrPath)) return;
                string rel = relOrPath.Trim();
                if (!string.IsNullOrWhiteSpace(installDir) && Path.IsPathRooted(rel))
                {
                    try
                    {
                        string relative = Path.GetRelativePath(installDir, rel);
                        if (!relative.StartsWith("..", StringComparison.Ordinal))
                        {
                            rel = relative;
                        }
                    }
                    catch { }
                }
                rel = rel.Replace('\\', '/');
                if (!candidates.Contains(rel, StringComparer.OrdinalIgnoreCase))
                {
                    candidates.Add(rel);
                }
            }

            if (!string.IsNullOrWhiteSpace(installDir) && Directory.Exists(installDir))
            {
                try
                {
                    PcGameScanResult scan = PcGameDeployService.ScanPcGameFolder(installDir);
                    foreach (PcBinaryCandidate c in scan.CandidateExes)
                    {
                        AddCandidate(c.RelativePath);
                    }
                }
                catch { }
            }

            string? resolvedFull = ResolveLaunchableExePath(_snapshot, _report);
            AddCandidate(intake?.LaunchExeRelative);
            AddCandidate(resolvedFull);
            AddCandidate(intake?.MainExeRelative);

            PcLaunchExeCombo.ItemsSource = candidates;
            string? activeTarget = !string.IsNullOrWhiteSpace(intake?.LaunchExeRelative)
                ? intake.LaunchExeRelative.Replace('\\', '/')
                : (!string.IsNullOrWhiteSpace(resolvedFull) && !string.IsNullOrWhiteSpace(installDir)
                    ? Path.GetRelativePath(installDir, resolvedFull).Replace('\\', '/')
                    : intake?.MainExeRelative?.Replace('\\', '/'));

            int selIdx = -1;
            if (!string.IsNullOrWhiteSpace(activeTarget))
            {
                selIdx = candidates.FindIndex(c => string.Equals(c, activeTarget, StringComparison.OrdinalIgnoreCase));
            }
            if (selIdx < 0 && candidates.Count > 0) selIdx = 0;
            PcLaunchExeCombo.SelectedIndex = selIdx;
            PcLaunchArgsBox.Text = intake?.LaunchArgs ?? _report.LaunchArgs ?? "";
        }
        finally
        {
            if (!prevLoading)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_loadUiGen == gen)
                    {
                        _loadingUi = false;
                    }
                }, DispatcherPriority.Background);
            }
        }
    }

    private void UpdatePcLaunchStatusTexts()
    {
        string? exePath = ResolveLaunchableExePath(_snapshot, _report);
        bool hasExe = exePath is not null;

        if (PcControlsExePathText is not null)
        {
            PcControlsExePathText.Text = hasExe
                ? $"Executable: {exePath}"
                : "Executable: (not found — link or reconnect this PC game)";
        }
        if (PcControlsLaunchBtn is not null)
        {
            PcControlsLaunchBtn.IsEnabled = hasExe;
            PcControlsLaunchBtn.Opacity = hasExe ? 1.0 : 0.45;
        }
        _canLaunchPort = hasExe;
        if (PcLaunchVanillaBtn is not null)
        {
            PcLaunchVanillaBtn.IsEnabled = hasExe;
            PcLaunchVanillaBtn.Opacity = hasExe ? 1.0 : 0.45;
        }
        if (string.Equals(_snapshot?.PlatformId, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase))
        {
            _headerProgressVisible = true;
            _headerProgressLabel = "VANILLA PC LAUNCHER";
            _headerProgressValue = hasExe
                ? $"In-Game Controls · {Path.GetFileName(exePath)} ready"
                : "In-Game Controls · Executable not found";
            _headerProgressColorHex = hasExe ? "#4ADE80" : "#F59E0B";
            _headerProgressPercent = hasExe ? 100.0 : 0.0;
            HeaderProgressChanged?.Invoke();
        }
    }

    private void SavePcLaunchConfig(bool notify)
    {
        if (_snapshot is null || !string.Equals(_snapshot.PlatformId, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string? selectedRel = PcLaunchExeCombo?.SelectedItem?.ToString()?.Trim();
        string? args = string.IsNullOrWhiteSpace(PcLaunchArgsBox?.Text) ? null : PcLaunchArgsBox.Text.Trim();

        _report.LaunchArgs = args;
        if (_snapshot.PortReport is not null && !ReferenceEquals(_snapshot.PortReport, _report))
        {
            _snapshot.PortReport.LaunchArgs = args;
        }

        if (!string.IsNullOrWhiteSpace(selectedRel))
        {
            string normalized = selectedRel.Replace('/', Path.DirectorySeparatorChar);
            string fullExe = Path.IsPathRooted(normalized)
                ? Path.GetFullPath(normalized)
                : (!string.IsNullOrWhiteSpace(_snapshot.PcInstallDir)
                    ? Path.GetFullPath(Path.Combine(_snapshot.PcInstallDir, normalized))
                    : "");
            if (!string.IsNullOrWhiteSpace(fullExe) && File.Exists(fullExe))
            {
                _report.ExePath = fullExe;
                if (_snapshot.PortReport is not null && !ReferenceEquals(_snapshot.PortReport, _report))
                {
                    _snapshot.PortReport.ExePath = fullExe;
                }
            }
        }

        string? semanticDir = _snapshot.SemanticDir ?? _snapshot.GameDir;
        if (!string.IsNullOrWhiteSpace(semanticDir))
        {
            PcGameDeployService.SaveLaunchConfig(semanticDir, selectedRel, args);
        }

        UpdatePcLaunchStatusTexts();
        ShowActionFeedback("Saved");

        if (notify)
        {
            SettingsSaved?.Invoke();
        }
    }

    private void OnPcLaunchConfigChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_loadingUi)
        {
            _pcLaunchSaveTimer.Stop();
            SavePcLaunchConfig(notify: true);
        }
    }

    private void OnPcLaunchArgsTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (!_loadingUi)
        {
            _pcLaunchSaveTimer.Stop();
            _pcLaunchSaveTimer.Start();
        }
    }

    private static string? ResolveLaunchArgs(GameCanvasSnapshot? snap, PortBoilerplateReport? report)
        => !string.IsNullOrWhiteSpace(report?.LaunchArgs)
            ? report.LaunchArgs
            : (!string.IsNullOrWhiteSpace(snap?.PortReport?.LaunchArgs) ? snap.PortReport.LaunchArgs : null);

    public static string? ResolveLaunchableExePath(GameCanvasSnapshot? snap, PortBoilerplateReport? report = null)
    {
        if (!string.IsNullOrWhiteSpace(report?.ExePath) && File.Exists(report.ExePath))
        {
            return report.ExePath;
        }
        if (!string.IsNullOrWhiteSpace(snap?.PortReport?.ExePath) && File.Exists(snap.PortReport.ExePath))
        {
            return snap.PortReport.ExePath;
        }
        if (snap is not null
            && !string.Equals(snap.PlatformId, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase))
        {
            string? portDir = report?.PortDir ?? snap.PortReport?.PortDir ?? snap.PcPortDir;
            string? discovered = PortBoilerplateAuditor.FindLaunchableExecutable(portDir);
            if (!string.IsNullOrWhiteSpace(discovered))
            {
                return discovered;
            }
        }
        if (snap is not null
            && string.Equals(snap.PlatformId, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(snap.RomFilePath)
            && snap.RomFilePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            && File.Exists(snap.RomFilePath))
        {
            return snap.RomFilePath;
        }
        if (snap is not null
            && string.Equals(snap.PlatformId, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase))
        {
            string? semanticDir = snap.SemanticDir ?? snap.GameDir;
            if (!string.IsNullOrWhiteSpace(semanticDir))
            {
                string? intakeExe = PcGameDeployService.ResolveLaunchExecutable(
                    PcGameDeployService.TryReadIntakeManifest(semanticDir));
                if (intakeExe is not null)
                {
                    return intakeExe;
                }
            }

            string? vanillaDir = PcGameDeployService.ResolveEffectiveVanillaDir(snap.PcInstallDir);
            if (!string.IsNullOrWhiteSpace(vanillaDir)
                && Directory.Exists(vanillaDir)
                && !string.IsNullOrWhiteSpace(snap.RomFilePath)
                && snap.RomFilePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                string cand = Path.Combine(vanillaDir, Path.GetFileName(snap.RomFilePath));
                if (File.Exists(cand))
                {
                    return cand;
                }
            }
        }
        return null;
    }

    public static bool TryLaunchGameExecutable(GameCanvasSnapshot? snap, PortBoilerplateReport? report = null)
    {
        string? exePath = ResolveLaunchableExePath(snap, report);
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return false;
        }

        string? launchArgs = ResolveLaunchArgs(snap, report);
        string workDir = Path.GetDirectoryName(exePath) ?? snap?.PcInstallDir ?? "";
        bool isPc = string.Equals(snap?.PlatformId, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase);
        string? logPath = isPc
            ? null
            : (report?.PortLogPath ?? PortLogService.ResolveLogPath(report?.PortDir ?? snap?.PcPortDir));
        string title = !string.IsNullOrWhiteSpace(snap?.Title)
            ? snap.Title
            : Path.GetFileNameWithoutExtension(exePath);

        return PortLogService.LaunchWithLogging(exePath, launchArgs ?? "", workDir, title, logPath);
    }

    public void ShowActionFeedback(string message)
        => ActionFeedbackRequested?.Invoke(message);

    private void OnDismissVerifyPortBannerClicked(object? sender, RoutedEventArgs e)
    {
        if (VerifyPortBanner is not null) VerifyPortBanner.IsVisible = false;
        if (BannersPanel is not null)
        {
            BannersPanel.IsVisible = (PcDeployPanel?.IsVisible == true)
                || (HybridPrepBanner?.IsVisible == true);
        }
    }

    private async void OnVerifyPortClicked(object? sender, RoutedEventArgs e)
    {
        string? portDir = _report.PortDir;
        if (string.IsNullOrWhiteSpace(portDir) || !Directory.Exists(portDir))
        {
            ShowActionFeedback("No PC port folder to verify");
            return;
        }

        string golemRoot = ToolchainManagerService.ResolveGolemRoot();
        bool usePythonVerifier = !OperatingSystem.IsWindows();
        string scriptPath = Path.Combine(golemRoot, "tools", usePythonVerifier ? "verify_port.py" : "verify_port.ps1");
        if (!File.Exists(scriptPath))
        {
            ShowActionFeedback(usePythonVerifier ? "verify_port.py not found" : "verify_port.ps1 not found");
            return;
        }

        ShowActionFeedback("Verifying port...");

        try
        {
            (int exitCode, string stdout, string stderr) = await Task.Run(() =>
            {
                ProcessStartInfo psi;
                if (usePythonVerifier)
                {
                    string pyExe = PlatformShell.FindSystemExecutable("python3", "python") ?? "python3";
                    psi = new ProcessStartInfo
                    {
                        FileName = pyExe,
                        WorkingDirectory = golemRoot,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    psi.ArgumentList.Add(scriptPath);
                    psi.ArgumentList.Add("--port-dir");
                    psi.ArgumentList.Add(portDir);
                    psi.ArgumentList.Add("--json");
                }
                else
                {
                    psi = new ProcessStartInfo
                    {
                        FileName = "powershell.exe",
                        Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" -PortDir \"{portDir}\" -Json",
                        WorkingDirectory = golemRoot,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                }
                using Process proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {psi.FileName}");
                string outTxt = proc.StandardOutput.ReadToEnd();
                string errTxt = proc.StandardError.ReadToEnd();
                if (!proc.WaitForExit(90_000))
                {
                    try { proc.Kill(); } catch { }
                    return (-1, outTxt, "Verification timed out after 90s.");
                }
                return (proc.ExitCode, outTxt, errTxt);
            });

            string status = exitCode == 0 ? "PASS" : "FAIL";
            string headline = $"PORT HEALTH CHECK — {status}";
            var detailLines = new List<string>();

            try
            {
                using var doc = JsonDocument.Parse(stdout);
                JsonElement root = doc.RootElement;
                if (root.TryGetProperty("status", out var stEl) && stEl.ValueKind == JsonValueKind.String)
                {
                    status = stEl.GetString() ?? status;
                }
                string summary = root.TryGetProperty("summary", out var smEl) && smEl.ValueKind == JsonValueKind.String
                    ? (smEl.GetString() ?? status)
                    : status;
                headline = $"PORT HEALTH CHECK — {summary}";
                if (root.TryGetProperty("checks", out var chkArr) && chkArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement chk in chkArr.EnumerateArray())
                    {
                        string cname = chk.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "check") : "check";
                        string cstat = chk.TryGetProperty("status", out var csEl) ? (csEl.GetString() ?? "WARN") : "WARN";
                        string cdet = chk.TryGetProperty("detail", out var cdEl) ? (cdEl.GetString() ?? "") : "";
                        string mark = cstat switch { "PASS" => "✓", "WARN" => "⚠", _ => "✗" };
                        detailLines.Add($"{mark} [{cname}] {cdet}");
                    }
                }
            }
            catch
            {
                string fallback = !string.IsNullOrWhiteSpace(stdout) ? stdout.Trim() : stderr.Trim();
                detailLines.Add(string.IsNullOrWhiteSpace(fallback) ? $"Exit code {exitCode}" : fallback);
            }

            if (VerifyPortBanner is not null && VerifyPortTitle is not null && VerifyPortDetail is not null)
            {
                bool isFail = string.Equals(status, "FAIL", StringComparison.OrdinalIgnoreCase);
                bool isWarn = string.Equals(status, "WARN", StringComparison.OrdinalIgnoreCase);
                VerifyPortBanner.Background = ParseBrush(isFail ? "#261215" : (isWarn ? "#241C0D" : "#0E1B16"));
                VerifyPortBanner.BorderBrush = ParseBrush(isFail ? "#EF4444" : (isWarn ? "#F59E0B" : "#10B981"));
                VerifyPortTitle.Foreground = ParseBrush(isFail ? "#FCA5A5" : (isWarn ? "#FCD34D" : "#6EE7B7"));
                VerifyPortTitle.Text = headline;
                VerifyPortDetail.Text = string.Join("\n", detailLines);
                VerifyPortBanner.IsVisible = true;
                if (BannersPanel is not null) BannersPanel.IsVisible = true;
            }

            ShowActionFeedback(status == "PASS" ? "Port verified ✓" : (status == "WARN" ? "Port verified (warnings)" : "Port check failed"));
        }
        catch (Exception ex)
        {
            ShowActionFeedback($"Verify failed: {ex.Message}");
        }
    }

    private void OnPushToHandheldClicked(object? sender, RoutedEventArgs e)
    {
        if (_snapshot is not null)
        {
            PushToHandheldRequested?.Invoke(_snapshot);
        }
    }

    private async void OnSendSavesToHandheldClicked(object? sender, RoutedEventArgs e)
    {
        if (_snapshot is null || SendSavesToHandheldRequested is null) return;

        List<(string PeerId, string Label)> targets = ResolveHandheldTargets?.Invoke() ?? [];
        if (targets.Count > 1 && sender is Control anchor)
        {
            var menu = new ContextMenu();
            foreach (var t in targets)
            {
                var item = new MenuItem { Header = $"Send Saves to {t.Label}" };
                string chosenId = t.PeerId;
                item.Click += async (_, _) => await DispatchSendSavesToTargetAsync(_snapshot, chosenId);
                menu.Items.Add(item);
            }
            menu.Open(anchor);
            return;
        }

        string? peerId = targets.Count == 1 ? targets[0].PeerId : null;
        await DispatchSendSavesToTargetAsync(_snapshot, peerId);
    }

    private async Task DispatchSendSavesToTargetAsync(GameCanvasSnapshot snap, string? peerId)
    {
        if (SendSavesToHandheldRequested is null) return;
        if (McSendSavesBtn is not null) McSendSavesBtn.IsEnabled = false;
        if (McSaveTransferStatusText is not null)
        {
            McSaveTransferStatusText.Foreground = ParseBrush("#CBD5E1");
            McSaveTransferStatusText.Text = "Sending save files to handheld...";
            McSaveTransferStatusText.IsVisible = true;
        }
        ShowActionFeedback("Sending saves...");

        try
        {
            string message = await SendSavesToHandheldRequested(snap, peerId);
            bool isErr = message.Contains("failed", StringComparison.OrdinalIgnoreCase)
                || message.Contains("No linked", StringComparison.OrdinalIgnoreCase)
                || message.Contains("No local save", StringComparison.OrdinalIgnoreCase);
            bool isConflict = message.Contains("conflict", StringComparison.OrdinalIgnoreCase)
                || message.Contains("staged", StringComparison.OrdinalIgnoreCase);
            if (McSaveTransferStatusText is not null)
            {
                McSaveTransferStatusText.Foreground = ParseBrush(isErr ? "#F87171" : (isConflict ? "#FCD34D" : "#6EE7B7"));
                McSaveTransferStatusText.Text = message;
                McSaveTransferStatusText.IsVisible = true;
            }
            ShowActionFeedback(message);
        }
        catch (Exception ex)
        {
            if (McSaveTransferStatusText is not null)
            {
                McSaveTransferStatusText.Foreground = ParseBrush("#F87171");
                McSaveTransferStatusText.Text = ex.Message;
                McSaveTransferStatusText.IsVisible = true;
            }
            ShowActionFeedback($"Send failed: {ex.Message}");
        }
        finally
        {
            string? mcDir = _report.MemcardDir;
            bool hasSaveFiles = !string.IsNullOrEmpty(mcDir)
                && Directory.Exists(mcDir)
                && Directory.EnumerateFiles(mcDir, "*", SearchOption.AllDirectories).Any();
            if (McSendSavesBtn is not null) McSendSavesBtn.IsEnabled = hasSaveFiles;
        }
    }

    private void OnLaunchPortClicked(object? sender, RoutedEventArgs e)
    {
        bool isPc = string.Equals(_snapshot?.PlatformId, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase);
        if (!isPc && !_isPortReadyToLaunch && _snapshot is not null)
        {
            GeneratePromptRequested?.Invoke(_snapshot);
            return;
        }

        _autoSaveTimer.Stop();
        _pcLaunchSaveTimer.Stop();
        if (!isPc && !string.IsNullOrEmpty(_report.PortDir) && Directory.Exists(_report.PortDir))
        {
            SaveSettingsToDisk();
        }
        if (ResolveLaunchableExePath(_snapshot, _report) is null) return;
        TryLaunchGameExecutable(_snapshot, _report);
    }

    private void UpdatePcDeployPanel()
    {
        if (PcDeployPanel is not null)
        {
            PcDeployPanel.IsVisible = false;
        }
        if (BannersPanel is not null)
        {
            BannersPanel.IsVisible = (PcDeployPanel?.IsVisible == true)
                || (HybridPrepBanner?.IsVisible == true)
                || (VerifyPortBanner?.IsVisible == true);
        }
    }

    private void ShowPcDeployStatus(string message, bool isError)
    {
        if (PcDeployActionStatusText is null) return;
        PcDeployActionStatusText.Text = message;
        PcDeployActionStatusText.Foreground = ParseBrush(isError ? "#FCA5A5" : "#6EE7B7");
        PcDeployActionStatusText.IsVisible = true;
    }

    private void OnPcDeployClicked(object? sender, RoutedEventArgs e)
    {
        if (_snapshot is null) return;
        string? installDir = _snapshot.PcInstallDir;
        string? portDir = _report.PortDir ?? _snapshot.PcPortDir;
        if (string.IsNullOrWhiteSpace(installDir) || string.IsNullOrWhiteSpace(portDir))
        {
            ShowPcDeployStatus("Missing linked PC install directory or pc port/ directory.", isError: true);
            return;
        }

        PcDeployResult res = PcGameDeployService.DeployToGameFolder(_snapshot.Title, installDir, portDir);
        ShowPcDeployStatus(res.Message, !res.Success);
        UpdatePcDeployPanel();
        SettingsSaved?.Invoke();
    }

    private void OnPcRestoreVanillaClicked(object? sender, RoutedEventArgs e)
    {
        if (_snapshot is null || string.IsNullOrWhiteSpace(_snapshot.PcInstallDir))
        {
            ShowPcDeployStatus("Missing linked PC install directory.", isError: true);
            return;
        }

        PcDeployResult res = PcGameDeployService.RestoreVanilla(_snapshot.PcInstallDir);
        ShowPcDeployStatus(res.Message, !res.Success);
        UpdatePcDeployPanel();
        SettingsSaved?.Invoke();
    }

    private void OnPcExportReleaseClicked(object? sender, RoutedEventArgs e)
    {
        if (_snapshot is null) return;
        string? portDir = _report.PortDir ?? _snapshot.PcPortDir;
        if (string.IsNullOrWhiteSpace(portDir))
        {
            ShowPcDeployStatus("Missing pc port/ directory.", isError: true);
            return;
        }

        PcDeployResult res = PcGameDeployService.ExportCleanReleaseZip(_snapshot.Title, portDir);
        ShowPcDeployStatus(res.Message, !res.Success);
        if (res.Success && !string.IsNullOrWhiteSpace(res.OutputPath) && File.Exists(res.OutputPath))
        {
            PlatformShell.RevealFile(res.OutputPath);
        }
    }

    private void OnPcLaunchVanillaClicked(object? sender, RoutedEventArgs e)
        => OnLaunchPortClicked(sender, e);

    private void OnOpenMemcardClicked(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_report.MemcardDir) || !Directory.Exists(_report.MemcardDir)) return;
        PlatformShell.OpenFolder(_report.MemcardDir);
    }

    private static Border BuildProgressBar(double pct, IBrush fill, double height)
    {
        double clamped = Math.Clamp(pct, 0.0, 100.0);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions($"{clamped:0.##}*,{Math.Max(0, 100.0 - clamped):0.##}*") };
        if (clamped > 0.0)
        {
            var bar = new Border { Background = fill, CornerRadius = new CornerRadius(height / 2.0) };
            Grid.SetColumn(bar, 0);
            grid.Children.Add(bar);
        }
        return new Border
        {
            Background = ParseBrush("#252834"),
            CornerRadius = new CornerRadius(height / 2.0),
            Height = height,
            ClipToBounds = true,
            Child = grid
        };
    }

    private static int GetInt(JsonObject obj, string key, int fallback)
    {
        if (obj[key] is JsonValue val && val.TryGetValue(out int n)) return n;
        if (obj[key] is JsonValue dv && dv.TryGetValue(out double d)) return (int)Math.Round(d);
        return fallback;
    }

    private static double GetDouble(JsonObject obj, string key, double fallback)
    {
        if (obj[key] is JsonValue val && val.TryGetValue(out double d)) return d;
        return fallback;
    }

    private static bool GetBool(JsonObject obj, string key, bool fallback)
        => obj[key] is JsonValue val && val.TryGetValue(out bool b) ? b : fallback;

    private static string GetStr(JsonObject obj, string key, string fallback)
        => obj[key] is JsonValue val && val.TryGetValue(out string? s) && s is not null ? s : fallback;

    private static string GetNodeAsString(JsonNode? node, string fallback)
    {
        if (node is null) return fallback;
        string s = node.ToString();
        return string.IsNullOrEmpty(s) ? fallback : s.Trim('"');
    }

    private static long SafeLen(string path)
    {
        try { return new FileInfo(path).Length; } catch { return 0; }
    }

    private void LoadPortVersionUi()
    {
        string? portDir = !string.IsNullOrWhiteSpace(_snapshot?.PcPortDir)
            ? _snapshot.PcPortDir
            : _report.PortDir;
        bool hasPort = !string.IsNullOrWhiteSpace(portDir) && Directory.Exists(portDir);

        if (!hasPort)
        {
            if (GeneralVersionBadgeText is not null) GeneralVersionBadgeText.Text = PortVersionService.FormatDisplay(PortVersionService.DefaultVersion);
            if (PortVersionStatusText is not null) PortVersionStatusText.Text = "";
            return;
        }

        PortVersionInfo info = PortVersionService.EnsureAutoVersioned(portDir);
        string disp = PortVersionService.FormatDisplay(info.Version);
        if (GeneralVersionBadgeText is not null)
        {
            GeneralVersionBadgeText.Text = disp;
        }
        if (PortVersionStatusText is not null)
        {
            PortVersionStatusText.Text = !string.IsNullOrWhiteSpace(info.UpdatedUtc)
                ? $"Auto-updated {info.UpdatedUtc}"
                : $"Auto-version {disp}";
        }
    }

    private static SolidColorBrush ParseBrush(string hex) => new(Color.Parse(hex));
}
