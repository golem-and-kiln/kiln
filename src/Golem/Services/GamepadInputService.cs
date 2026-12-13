using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using DecompObserver.Views;

namespace Golem.Play.Services;

public enum GamepadNavAction
{
    Up,
    Down,
    Left,
    Right,
    Confirm,
    Back,
    SyncAction,
    SecondaryAction,
    PrevTab,
    NextTab
}

public sealed record LinuxJsDeviceInfo(
    string Path,
    string Name,
    string VendorHex,
    string ProductHex,
    bool IsPlayStation);

/// <summary>
/// Filters noisy analog thumbstick movement into crisp 4-way navigation with
/// dominant-axis locking, hysteresis, and release snapback suppression.
/// </summary>
public sealed class GamepadStickFilter
{
    public const short EngageThreshold = 19000;
    public const short ReleaseThreshold = 10500;
    public const double AxisDominanceRatio = 1.35;
    public const int SnapbackGuardMs = 75;
    public const short RightStickDeadzone = 7500;

    private GamepadNavAction? _currentDir;
    private GamepadNavAction? _lastNonZeroDir;
    private DateTime _releasedUtc = DateTime.MinValue;

    public GamepadNavAction? CurrentDirection => _currentDir;

    public void Reset()
    {
        _currentDir = null;
        _lastNonZeroDir = null;
        _releasedUtc = DateTime.MinValue;
    }

    public GamepadNavAction? UpdateLeftStick(short rawX, short rawY, DateTime nowUtc, bool invertY = false)
    {
        int sx = rawX;
        int sy = invertY ? -(int)rawY : (int)rawY;
        int absX = Math.Abs(sx);
        int absY = Math.Abs(sy);

        GamepadNavAction? xDir = sx < 0 ? GamepadNavAction.Left : (sx > 0 ? GamepadNavAction.Right : null);
        GamepadNavAction? yDir = sy < 0 ? GamepadNavAction.Up : (sy > 0 ? GamepadNavAction.Down : null);

        if (_currentDir is GamepadNavAction cur)
        {
            bool curHoriz = cur is GamepadNavAction.Left or GamepadNavAction.Right;
            if (curHoriz)
            {
                bool samePolarity = cur == GamepadNavAction.Left ? sx < 0 : sx > 0;
                if (samePolarity && absX >= ReleaseThreshold)
                {
                    if (absY >= EngageThreshold && absY >= absX * AxisDominanceRatio && yDir is not null)
                    {
                        _currentDir = yDir;
                        return _currentDir;
                    }
                    return _currentDir;
                }
            }
            else
            {
                bool samePolarity = cur == GamepadNavAction.Up ? sy < 0 : sy > 0;
                if (samePolarity && absY >= ReleaseThreshold)
                {
                    if (absX >= EngageThreshold && absX >= absY * AxisDominanceRatio && xDir is not null)
                    {
                        _currentDir = xDir;
                        return _currentDir;
                    }
                    return _currentDir;
                }
            }

            _lastNonZeroDir = cur;
            _releasedUtc = nowUtc;
            _currentDir = null;
        }

        if (absX < EngageThreshold && absY < EngageThreshold)
        {
            return null;
        }

        GamepadNavAction? candidate = absX >= absY ? xDir : yDir;
        if (candidate is null) return null;

        if (_lastNonZeroDir is GamepadNavAction prev
            && candidate == GetOpposite(prev)
            && (nowUtc - _releasedUtc).TotalMilliseconds < SnapbackGuardMs)
        {
            return null;
        }

        _currentDir = candidate;
        return _currentDir;
    }

    public static double ComputeRightStickScrollDelta(short rawRy, bool invertY = false)
    {
        int signed = invertY ? -(int)rawRy : (int)rawRy;
        int abs = Math.Abs(signed);
        if (abs < RightStickDeadzone) return 0.0;

        double norm = Math.Clamp((abs - RightStickDeadzone) / (32767.0 - RightStickDeadzone), 0.0, 1.0);
        return Math.Sign(signed) * Math.Pow(norm, 1.35) * 24.0;
    }

    private static GamepadNavAction GetOpposite(GamepadNavAction dir) => dir switch
    {
        GamepadNavAction.Left => GamepadNavAction.Right,
        GamepadNavAction.Right => GamepadNavAction.Left,
        GamepadNavAction.Up => GamepadNavAction.Down,
        GamepadNavAction.Down => GamepadNavAction.Up,
        _ => dir
    };
}

public sealed class GamepadInputService : IDisposable
{
    private const int O_RDONLY = 0;
    private const int O_NONBLOCK = 0x800;
    private const int LINUX_EAGAIN = 11;
    private const int LINUX_EINTR = 4;
    private const nuint JSIOCGAXMAP = 0x80406a32u;
    private const nuint JSIOCGBTNMAP = 0x84006a34u;

    private sealed class LinuxOpenPad : IDisposable
    {
        public int Fd;
        public LinuxJsDeviceInfo Info;
        public readonly byte[] AxMap = new byte[64];
        public bool HasAxMap;
        public readonly ushort[] BtnMap = new ushort[512];
        public bool HasBtnMap;
        public short Lx;
        public short Ly;
        public short Ry;
        public int HatX;
        public int HatY;
        public bool DpadUp;
        public bool DpadDown;
        public bool DpadLeft;
        public bool DpadRight;
        public readonly GamepadStickFilter StickFilter = new();
        public GamepadNavAction? ActiveDir;
        public DateTime NextRepeatUtc = DateTime.MinValue;

        public LinuxOpenPad(int fd, LinuxJsDeviceInfo info)
        {
            Fd = fd;
            Info = info;
        }

        public void Dispose()
        {
            if (Fd >= 0)
            {
                try { _ = posix_close(Fd); } catch { }
                Fd = -1;
            }
        }
    }

    private readonly CancellationTokenSource _cts = new();
    private readonly Task _pollTask;
    private readonly ConcurrentDictionary<string, bool> _linuxActiveDevices = new(StringComparer.Ordinal);
    private volatile bool _paused;
    private volatile bool _resyncBaseline;
    private volatile int _glyphStyleInt = (int)ControllerGlyphStyle.Xbox;
    private bool _disposed;

    public event Action<GamepadNavAction>? ActionTriggered;
    public event Action<double>? RightStickScroll;
    public event Action<ControllerGlyphStyle>? GlyphStyleChanged;

    public bool IsPaused => _paused;
    public bool IsConnected { get; private set; }
    public ControllerGlyphStyle ActiveGlyphStyle => (ControllerGlyphStyle)_glyphStyleInt;

    public GamepadInputService()
    {
        _pollTask = Task.Run(() => PollLoopAsync(_cts.Token));
    }

    public void Pause() => _paused = true;
    public void Resume()
    {
        _resyncBaseline = true;
        _paused = false;
    }

    public static bool IsIgnoredLinuxGamepadName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return name.Contains("Motion Sensors", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Touchpad", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Trackpad", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Accelerometer", StringComparison.OrdinalIgnoreCase)
            || name.Contains("IMU", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Keyboard", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Mouse", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSteamVirtualGamepad(string? name, string? vendorHex, string? productHex)
    {
        if (!string.IsNullOrWhiteSpace(name)
            && name.Contains("Steam Virtual Gamepad", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string v = NormalizeUsbHexId(vendorHex);
        string p = NormalizeUsbHexId(productHex);
        return string.Equals(v, "28de", StringComparison.OrdinalIgnoreCase)
            && string.Equals(p, "11ff", StringComparison.OrdinalIgnoreCase);
    }

    public static List<LinuxJsDeviceInfo> SelectPreferredLinuxGamepads(
        IReadOnlyList<LinuxJsDeviceInfo> rawDevices,
        bool isGamingMode)
    {
        var valid = rawDevices
            .Where(d => !IsIgnoredLinuxGamepadName(d.Name))
            .ToList();
        if (valid.Count <= 1) return valid;

        var steamVirtual = valid
            .Where(d => IsSteamVirtualGamepad(d.Name, d.VendorHex, d.ProductHex))
            .ToList();
        if (steamVirtual.Count > 0)
        {
            return steamVirtual;
        }

        if (isGamingMode)
        {
            bool hasRawHandheld = valid.Any(d =>
                d.Name.Contains("Valve", StringComparison.OrdinalIgnoreCase)
                || d.Name.Contains("Steam Deck", StringComparison.OrdinalIgnoreCase)
                || d.Name.Contains("Legion", StringComparison.OrdinalIgnoreCase));
            var xboxVirtual = valid
                .Where(d => d.Name.Contains("X-Box 360", StringComparison.OrdinalIgnoreCase)
                    || d.Name.Contains("Xbox 360", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (hasRawHandheld && xboxVirtual.Count > 0)
            {
                return xboxVirtual;
            }
        }

        return valid;
    }

    private static string NormalizeUsbHexId(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return "";
        string trimmed = hex.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[2..];
        }
        return trimmed.TrimStart('0').ToLowerInvariant();
    }

    public static bool IsPlayStationDevice(string? name, string? vendorHex)
    {
        if (!string.IsNullOrWhiteSpace(vendorHex))
        {
            string normVendor = vendorHex.Trim().TrimStart('0', 'x', 'X');
            if (string.Equals(normVendor, "54c", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (string.IsNullOrWhiteSpace(name)) return false;
        return name.Contains("DualSense", StringComparison.OrdinalIgnoreCase)
            || name.Contains("DualShock", StringComparison.OrdinalIgnoreCase)
            || name.Contains("PlayStation", StringComparison.OrdinalIgnoreCase)
            || name.Contains("PS5", StringComparison.OrdinalIgnoreCase)
            || name.Contains("PS4", StringComparison.OrdinalIgnoreCase)
            || name.Contains("PS3", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Sony", StringComparison.OrdinalIgnoreCase);
    }

    private void SetActiveGlyphStyle(ControllerGlyphStyle style)
    {
        int next = (int)style;
        int prev = Interlocked.Exchange(ref _glyphStyleInt, next);
        if (prev != next)
        {
            GlyphStyleChanged?.Invoke(style);
        }
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        if (OperatingSystem.IsLinux())
        {
            await PollLinuxJsAsync(ct).ConfigureAwait(false);
        }
        else if (OperatingSystem.IsWindows())
        {
            await PollWindowsXInputAsync(ct).ConfigureAwait(false);
        }
    }

    private static List<LinuxJsDeviceInfo> EnumerateRawLinuxGamepads()
    {
        var list = new List<LinuxJsDeviceInfo>();
        for (int i = 0; i < 16; i++)
        {
            string devPath = $"/dev/input/js{i}";
            if (!File.Exists(devPath)) continue;

            string sysBase = $"/sys/class/input/js{i}/device";
            string name = TryReadSysAttr(Path.Combine(sysBase, "name")) ?? "";
            if (IsIgnoredLinuxGamepadName(name)) continue;

            string vendorHex = TryReadSysAttr(Path.Combine(sysBase, "id", "vendor")) ?? "";
            string productHex = TryReadSysAttr(Path.Combine(sysBase, "id", "product")) ?? "";
            bool isPs = IsPlayStationDevice(name, vendorHex);
            list.Add(new LinuxJsDeviceInfo(devPath, name, vendorHex, productHex, isPs));
        }
        return list;
    }

    private static string? TryReadSysAttr(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                return File.ReadAllText(path).Trim();
            }
        }
        catch
        {
        }
        return null;
    }

    private static LinuxOpenPad? TryOpenLinuxPad(LinuxJsDeviceInfo dev)
    {
        int fd = posix_open(dev.Path, O_RDONLY | O_NONBLOCK);
        if (fd < 0) return null;

        var pad = new LinuxOpenPad(fd, dev);
        try
        {
            if (posix_ioctl(fd, JSIOCGAXMAP, pad.AxMap) >= 0)
            {
                pad.HasAxMap = true;
            }
            if (posix_ioctl(fd, JSIOCGBTNMAP, pad.BtnMap) >= 0)
            {
                pad.HasBtnMap = true;
            }
        }
        catch
        {
        }
        return pad;
    }

    private async Task PollLinuxJsAsync(CancellationToken ct)
    {
        var openPads = new Dictionary<string, LinuxOpenPad>(StringComparer.Ordinal);
        byte[] buffer = new byte[1024]; // up to 128 x 8-byte js_event structs per read()
        DateTime nextScanUtc = DateTime.MinValue;
        int lastEmitPadFd = -1;
        GamepadNavAction? lastEmitAction = null;
        DateTime lastEmitUtc = DateTime.MinValue;

        void EmitFromPad(int padFd, GamepadNavAction action, DateTime nowUtc)
        {
            if (openPads.Count > 1
                && padFd != lastEmitPadFd
                && lastEmitAction == action
                && (nowUtc - lastEmitUtc).TotalMilliseconds < 35)
            {
                return;
            }
            lastEmitPadFd = padFd;
            lastEmitAction = action;
            lastEmitUtc = nowUtc;
            Emit(action);
        }

        try
        {
            while (!ct.IsCancellationRequested)
            {
                DateTime nowUtc = DateTime.UtcNow;

                if (nowUtc >= nextScanUtc)
                {
                    nextScanUtc = nowUtc.AddMilliseconds(750);
                    List<LinuxJsDeviceInfo> rawDevices = EnumerateRawLinuxGamepads();
                    List<LinuxJsDeviceInfo> preferred = SelectPreferredLinuxGamepads(
                        rawDevices,
                        SteamShortcutService.IsRunningInsideGamingMode());

                    var preferredPaths = new HashSet<string>(preferred.Select(p => p.Path), StringComparer.Ordinal);
                    foreach (string stalePath in openPads.Keys.Where(k => !preferredPaths.Contains(k)).ToList())
                    {
                        if (openPads.Remove(stalePath, out LinuxOpenPad? oldPad))
                        {
                            oldPad.Dispose();
                        }
                        _linuxActiveDevices.TryRemove(stalePath, out _);
                    }

                    foreach (LinuxJsDeviceInfo dev in preferred)
                    {
                        if (!openPads.ContainsKey(dev.Path))
                        {
                            LinuxOpenPad? pad = TryOpenLinuxPad(dev);
                            if (pad is not null)
                            {
                                openPads[dev.Path] = pad;
                                _linuxActiveDevices[dev.Path] = dev.IsPlayStation;
                            }
                        }
                    }

                    IsConnected = openPads.Count > 0;
                    if (openPads.Count == 0)
                    {
                        SetActiveGlyphStyle(ControllerGlyphStyle.Xbox);
                    }
                    else if (rawDevices.Any(d => d.IsPlayStation) && openPads.Values.All(p => p.Info.IsPlayStation || IsSteamVirtualGamepad(p.Info.Name, p.Info.VendorHex, p.Info.ProductHex)))
                    {
                        SetActiveGlyphStyle(ControllerGlyphStyle.PlayStation);
                    }
                }

                bool wasPaused = _paused;
                List<string>? toRemove = null;
                double combinedRightScroll = 0.0;

                foreach (var kv in openPads)
                {
                    LinuxOpenPad pad = kv.Value;
                    bool disconnected = false;
                    bool sawUserActivity = false;

                    // Drain every pending js_event immediately (non-blocking)
                    while (true)
                    {
                        nint bytesRead = posix_read(pad.Fd, buffer, (nuint)buffer.Length);
                        if (bytesRead < 0)
                        {
                            int err = Marshal.GetLastWin32Error();
                            if (err == LINUX_EAGAIN || err == LINUX_EINTR)
                            {
                                break;
                            }
                            disconnected = true;
                            break;
                        }
                        if (bytesRead == 0)
                        {
                            disconnected = true;
                            break;
                        }

                        int count = (int)(bytesRead / 8);
                        for (int idx = 0; idx < count; idx++)
                        {
                            int offset = idx * 8;
                            short value = BitConverter.ToInt16(buffer, offset + 4);
                            byte rawType = buffer[offset + 6];
                            bool isInit = (rawType & 0x80) != 0;
                            byte type = (byte)(rawType & ~0x80);
                            byte number = buffer[offset + 7];

                            if (wasPaused)
                            {
                                continue;
                            }

                            if (type == 1) // button
                            {
                                bool pressed = value != 0;
                                ushort evCode = pad.HasBtnMap && number < pad.BtnMap.Length
                                    ? pad.BtnMap[number]
                                    : (ushort)0;

                                if (evCode is >= 0x220 and <= 0x223)
                                {
                                    switch (evCode)
                                    {
                                        case 0x220: pad.DpadUp = pressed; break;
                                        case 0x221: pad.DpadDown = pressed; break;
                                        case 0x222: pad.DpadLeft = pressed; break;
                                        case 0x223: pad.DpadRight = pressed; break;
                                    }
                                    if (!isInit && pressed) sawUserActivity = true;
                                }
                                else if (!isInit && pressed)
                                {
                                    sawUserActivity = true;
                                    if (evCode != 0 && TryMapLinuxEvdevButton(evCode, pad.Info.IsPlayStation, out GamepadNavAction mappedBtn))
                                    {
                                        EmitFromPad(pad.Fd, mappedBtn, nowUtc);
                                    }
                                    else if (TryMapLinuxButton(number, pad.Info.IsPlayStation, out GamepadNavAction fallbackBtn))
                                    {
                                        EmitFromPad(pad.Fd, fallbackBtn, nowUtc);
                                    }
                                }
                            }
                            else if (type == 2) // axis
                            {
                                byte absCode = pad.HasAxMap && number < pad.AxMap.Length
                                    ? pad.AxMap[number]
                                    : FallbackAxisIndexToEvdevAbs(number);

                                switch (absCode)
                                {
                                    case 0x00: // ABS_X (Left Stick X)
                                        pad.Lx = value;
                                        if (!isInit && Math.Abs((int)value) >= GamepadStickFilter.EngageThreshold) sawUserActivity = true;
                                        break;
                                    case 0x01: // ABS_Y (Left Stick Y)
                                        pad.Ly = value;
                                        if (!isInit && Math.Abs((int)value) >= GamepadStickFilter.EngageThreshold) sawUserActivity = true;
                                        break;
                                    case 0x04: // ABS_RY (Right Stick Y)
                                        pad.Ry = value;
                                        if (!isInit && Math.Abs((int)value) >= GamepadStickFilter.RightStickDeadzone) sawUserActivity = true;
                                        break;
                                    case 0x10: // ABS_HAT0X (D-Pad X)
                                        pad.HatX = value < -16000 ? -1 : value > 16000 ? 1 : 0;
                                        if (!isInit && pad.HatX != 0) sawUserActivity = true;
                                        break;
                                    case 0x11: // ABS_HAT0Y (D-Pad Y)
                                        pad.HatY = value < -16000 ? -1 : value > 16000 ? 1 : 0;
                                        if (!isInit && pad.HatY != 0) sawUserActivity = true;
                                        break;
                                }
                            }
                        }
                    }

                    if (disconnected)
                    {
                        toRemove ??= new List<string>();
                        toRemove.Add(kv.Key);
                        continue;
                    }

                    if (wasPaused)
                    {
                        pad.Lx = 0;
                        pad.Ly = 0;
                        pad.Ry = 0;
                        pad.HatX = 0;
                        pad.HatY = 0;
                        pad.DpadUp = false;
                        pad.DpadDown = false;
                        pad.DpadLeft = false;
                        pad.DpadRight = false;
                        pad.StickFilter.Reset();
                        pad.ActiveDir = null;
                        continue;
                    }

                    if (sawUserActivity)
                    {
                        bool preferPs = pad.Info.IsPlayStation ||
                            (IsSteamVirtualGamepad(pad.Info.Name, pad.Info.VendorHex, pad.Info.ProductHex)
                             && ActiveGlyphStyle == ControllerGlyphStyle.PlayStation);
                        SetActiveGlyphStyle(preferPs ? ControllerGlyphStyle.PlayStation : ControllerGlyphStyle.Xbox);
                    }

                    // D-Pad overrides Left Stick for clean cardinal movement
                    int dpadX = pad.HatX != 0 ? pad.HatX : ((pad.DpadRight ? 1 : 0) - (pad.DpadLeft ? 1 : 0));
                    int dpadY = pad.HatY != 0 ? pad.HatY : ((pad.DpadDown ? 1 : 0) - (pad.DpadUp ? 1 : 0));

                    GamepadNavAction? stickDir = pad.StickFilter.UpdateLeftStick(pad.Lx, pad.Ly, nowUtc, invertY: false);
                    GamepadNavAction? effectiveDir = dpadY < 0
                        ? GamepadNavAction.Up
                        : dpadY > 0
                            ? GamepadNavAction.Down
                            : dpadX < 0
                                ? GamepadNavAction.Left
                                : dpadX > 0
                                    ? GamepadNavAction.Right
                                    : stickDir;

                    if (effectiveDir != pad.ActiveDir)
                    {
                        pad.ActiveDir = effectiveDir;
                        if (effectiveDir is GamepadNavAction newDir)
                        {
                            EmitFromPad(pad.Fd, newDir, nowUtc);
                            pad.NextRepeatUtc = nowUtc.AddMilliseconds(350);
                        }
                    }
                    else if (pad.ActiveDir is GamepadNavAction heldDir && nowUtc >= pad.NextRepeatUtc)
                    {
                        EmitFromPad(pad.Fd, heldDir, nowUtc);
                        pad.NextRepeatUtc = nowUtc.AddMilliseconds(120);
                    }

                    double rScroll = GamepadStickFilter.ComputeRightStickScrollDelta(pad.Ry, invertY: false);
                    if (Math.Abs(rScroll) > 0.01)
                    {
                        combinedRightScroll += rScroll;
                    }
                }

                if (toRemove is not null)
                {
                    foreach (string deadPath in toRemove)
                    {
                        if (openPads.Remove(deadPath, out LinuxOpenPad? deadPad))
                        {
                            deadPad.Dispose();
                        }
                        _linuxActiveDevices.TryRemove(deadPath, out _);
                    }
                    IsConnected = openPads.Count > 0;
                }

                if (!wasPaused && Math.Abs(combinedRightScroll) > 0.01)
                {
                    RightStickScroll?.Invoke(combinedRightScroll);
                }

                await Task.Delay(wasPaused ? 100 : 16, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            foreach (LinuxOpenPad pad in openPads.Values)
            {
                pad.Dispose();
            }
            openPads.Clear();
            _linuxActiveDevices.Clear();
            IsConnected = false;
        }
    }

    private static byte FallbackAxisIndexToEvdevAbs(byte index) => index switch
    {
        0 => 0x00, // ABS_X
        1 => 0x01, // ABS_Y
        2 => 0x02, // ABS_Z
        3 => 0x03, // ABS_RX
        4 => 0x04, // ABS_RY
        5 => 0x05, // ABS_RZ
        6 => 0x10, // ABS_HAT0X
        7 => 0x11, // ABS_HAT0Y
        _ => 0xFF
    };

    private static bool TryMapLinuxEvdevButton(ushort evCode, bool isPlayStation, out GamepadNavAction action)
    {
        switch (evCode)
        {
            case 0x130: action = GamepadNavAction.Confirm; return true; // BTN_SOUTH
            case 0x131: action = GamepadNavAction.Back; return true;    // BTN_EAST
            case 0x133: // BTN_NORTH (Triangle on PS, X/Y depending on kernel driver)
                action = isPlayStation ? GamepadNavAction.SecondaryAction : GamepadNavAction.SyncAction;
                return true;
            case 0x134: // BTN_WEST
                action = isPlayStation ? GamepadNavAction.SyncAction : GamepadNavAction.SecondaryAction;
                return true;
            case 0x136: action = GamepadNavAction.PrevTab; return true; // BTN_TL
            case 0x137: action = GamepadNavAction.NextTab; return true; // BTN_TR
            default:
                action = default;
                return false;
        }
    }

    private static bool TryMapLinuxButton(byte number, bool isPlayStation, out GamepadNavAction action)
    {
        if (isPlayStation)
        {
            switch (number)
            {
                case 0: action = GamepadNavAction.Confirm; return true;         // Cross
                case 1: action = GamepadNavAction.Back; return true;            // Circle
                case 2: action = GamepadNavAction.SecondaryAction; return true; // Triangle
                case 3: action = GamepadNavAction.SyncAction; return true;      // Square
                case 4: action = GamepadNavAction.PrevTab; return true;         // L1
                case 5: action = GamepadNavAction.NextTab; return true;         // R1
            }
        }
        else
        {
            switch (number)
            {
                case 0: action = GamepadNavAction.Confirm; return true;         // A
                case 1: action = GamepadNavAction.Back; return true;            // B
                case 2: action = GamepadNavAction.SyncAction; return true;      // X
                case 3: action = GamepadNavAction.SecondaryAction; return true; // Y
                case 4: action = GamepadNavAction.PrevTab; return true;         // LB
                case 5: action = GamepadNavAction.NextTab; return true;         // RB
            }
        }
        action = default;
        return false;
    }

    private async Task PollWindowsXInputAsync(CancellationToken ct)
    {
        ushort prevButtons = 0;
        var stickFilter = new GamepadStickFilter();
        GamepadNavAction? activeDir = null;
        DateTime nextRepeat = DateTime.MinValue;
        DateTime nextHidScan = DateTime.MinValue;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                DateTime now = DateTime.UtcNow;
                if (now >= nextHidScan)
                {
                    nextHidScan = now.AddSeconds(1);
                    bool hasSonyHid = DetectWindowsPlayStationController();
                    SetActiveGlyphStyle(hasSonyHid ? ControllerGlyphStyle.PlayStation : ControllerGlyphStyle.Xbox);
                }

                if (_paused)
                {
                    stickFilter.Reset();
                    activeDir = null;
                    await Task.Delay(100, ct).ConfigureAwait(false);
                    continue;
                }

                if (TryGetXInputState(0, out XInputState state))
                {
                    IsConnected = true;
                    if (_resyncBaseline)
                    {
                        prevButtons = state.Gamepad.Buttons;
                        int baseDpadX = ((prevButtons & 0x0008) != 0 ? 1 : 0) - ((prevButtons & 0x0004) != 0 ? 1 : 0);
                        int baseDpadY = ((prevButtons & 0x0002) != 0 ? 1 : 0) - ((prevButtons & 0x0001) != 0 ? 1 : 0);
                        GamepadNavAction? baseStickDir = stickFilter.UpdateLeftStick(
                            state.Gamepad.ThumbLX,
                            state.Gamepad.ThumbLY,
                            now,
                            invertY: true);
                        activeDir = baseDpadY < 0
                            ? GamepadNavAction.Up
                            : baseDpadY > 0
                                ? GamepadNavAction.Down
                                : baseDpadX < 0
                                    ? GamepadNavAction.Left
                                    : baseDpadX > 0
                                        ? GamepadNavAction.Right
                                        : baseStickDir;
                        nextRepeat = now.AddMilliseconds(350);
                        _resyncBaseline = false;
                        await Task.Delay(16, ct).ConfigureAwait(false);
                        continue;
                    }
                    ushort btns = state.Gamepad.Buttons;
                    ushort newlyPressed = (ushort)(btns & ~prevButtons);
                    prevButtons = btns;

                    if ((newlyPressed & 0x1000) != 0) Emit(GamepadNavAction.Confirm);         // A / Cross
                    if ((newlyPressed & 0x2000) != 0) Emit(GamepadNavAction.Back);            // B / Circle
                    if ((newlyPressed & 0x4000) != 0) Emit(GamepadNavAction.SyncAction);      // X / Square
                    if ((newlyPressed & 0x8000) != 0) Emit(GamepadNavAction.SecondaryAction); // Y / Triangle
                    if ((newlyPressed & 0x0100) != 0) Emit(GamepadNavAction.PrevTab);         // LB / L1
                    if ((newlyPressed & 0x0200) != 0) Emit(GamepadNavAction.NextTab);         // RB / R1

                    int dpadX = ((btns & 0x0008) != 0 ? 1 : 0) - ((btns & 0x0004) != 0 ? 1 : 0);
                    int dpadY = ((btns & 0x0002) != 0 ? 1 : 0) - ((btns & 0x0001) != 0 ? 1 : 0);
                    GamepadNavAction? stickDir = stickFilter.UpdateLeftStick(
                        state.Gamepad.ThumbLX,
                        state.Gamepad.ThumbLY,
                        now,
                        invertY: true);
                    GamepadNavAction? effectiveDir = dpadY < 0
                        ? GamepadNavAction.Up
                        : dpadY > 0
                            ? GamepadNavAction.Down
                            : dpadX < 0
                                ? GamepadNavAction.Left
                                : dpadX > 0
                                    ? GamepadNavAction.Right
                                    : stickDir;

                    if (effectiveDir != activeDir)
                    {
                        activeDir = effectiveDir;
                        if (effectiveDir is GamepadNavAction newDir)
                        {
                            Emit(newDir);
                            nextRepeat = now.AddMilliseconds(350);
                        }
                    }
                    else if (activeDir is GamepadNavAction heldDir && now >= nextRepeat)
                    {
                        Emit(heldDir);
                        nextRepeat = now.AddMilliseconds(120);
                    }

                    double rScroll = GamepadStickFilter.ComputeRightStickScrollDelta(
                        state.Gamepad.ThumbRY,
                        invertY: true);
                    if (Math.Abs(rScroll) > 0.01)
                    {
                        RightStickScroll?.Invoke(rScroll);
                    }
                }
                else
                {
                    IsConnected = ActiveGlyphStyle == ControllerGlyphStyle.PlayStation;
                }

                await Task.Delay(16, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
        }
    }

    private static bool DetectWindowsPlayStationController()
    {
        try
        {
            uint count = 0;
            uint structSize = (uint)Marshal.SizeOf<RAWINPUTDEVICELIST>();
            if (GetRawInputDeviceList(null, ref count, structSize) != 0 || count == 0)
            {
                return false;
            }

            var list = new RAWINPUTDEVICELIST[count];
            uint fetched = GetRawInputDeviceList(list, ref count, structSize);
            if (fetched == uint.MaxValue) return false;

            const uint rimTypeHid = 2;
            const uint ridiDeviceInfo = 0x2000000b;
            const uint sonyVendorId = 0x054C;

            for (int i = 0; i < fetched; i++)
            {
                if (list[i].dwType != rimTypeHid || list[i].hDevice == IntPtr.Zero) continue;

                uint infoSize = 0;
                _ = GetRawInputDeviceInfoW(list[i].hDevice, ridiDeviceInfo, null, ref infoSize);
                if (infoSize < 24 || infoSize > 256) continue;

                byte[] buf = new byte[infoSize];
                BitConverter.TryWriteBytes(buf, infoSize);
                uint res = GetRawInputDeviceInfoW(list[i].hDevice, ridiDeviceInfo, buf, ref infoSize);
                if (res == uint.MaxValue || res < 24) continue;

                uint dwType = BitConverter.ToUInt32(buf, 4);
                uint vendorId = BitConverter.ToUInt32(buf, 8);
                ushort usagePage = BitConverter.ToUInt16(buf, 20);
                ushort usage = BitConverter.ToUInt16(buf, 22);

                if (dwType == rimTypeHid
                    && vendorId == sonyVendorId
                    && usagePage == 0x0001
                    && (usage == 0x0004 || usage == 0x0005))
                {
                    return true;
                }
            }
        }
        catch
        {
        }
        return false;
    }

    private void Emit(GamepadNavAction action) => ActionTriggered?.Invoke(action);

    public static async Task<string?> CaptureNextBindingAsync(CancellationToken ct)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return await CaptureWindowsXInputAsync(ct).ConfigureAwait(false);
            }
            if (OperatingSystem.IsLinux())
            {
                return await CaptureLinuxJsAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        return null;
    }

    private static async Task<string?> CaptureWindowsXInputAsync(CancellationToken ct)
    {
        ushort prevButtons = 0;
        bool prevLt = false;
        bool prevRt = false;
        int prevLxDir = 0;
        int prevLyDir = 0;
        int prevRxDir = 0;
        int prevRyDir = 0;

        if (TryGetMergedXInput(out ushort initBtns, out byte initLt, out byte initRt, out short initLx, out short initLy, out short initRx, out short initRy))
        {
            prevButtons = initBtns;
            prevLt = initLt >= 100;
            prevRt = initRt >= 100;
            prevLxDir = Math.Abs((int)initLx) >= 20000 ? Math.Sign(initLx) : 0;
            prevLyDir = Math.Abs((int)initLy) >= 20000 ? Math.Sign(initLy) : 0;
            prevRxDir = Math.Abs((int)initRx) >= 20000 ? Math.Sign(initRx) : 0;
            prevRyDir = Math.Abs((int)initRy) >= 20000 ? Math.Sign(initRy) : 0;
        }

        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(16, ct).ConfigureAwait(false);
            if (!TryGetMergedXInput(out ushort btns, out byte lt, out byte rt, out short lx, out short ly, out short rx, out short ry))
            {
                continue;
            }

            ushort newlyPressed = (ushort)(btns & ~prevButtons);
            prevButtons = btns;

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
            if (matched is null && ltNow && !prevLt) matched = "LT";
            if (matched is null && rtNow && !prevRt) matched = "RT";
            prevLt = ltNow;
            prevRt = rtNow;

            int lxDir = Math.Abs((int)lx) >= 20000 ? Math.Sign(lx) : 0;
            int lyDir = Math.Abs((int)ly) >= 20000 ? Math.Sign(ly) : 0;
            int rxDir = Math.Abs((int)rx) >= 20000 ? Math.Sign(rx) : 0;
            int ryDir = Math.Abs((int)ry) >= 20000 ? Math.Sign(ry) : 0;

            if (matched is null && lyDir != 0 && lyDir != prevLyDir)
                matched = lyDir > 0 ? "Left Stick Up" : "Left Stick Down";
            if (matched is null && lxDir != 0 && lxDir != prevLxDir)
                matched = lxDir > 0 ? "Left Stick Right" : "Left Stick Left";
            if (matched is null && ryDir != 0 && ryDir != prevRyDir)
                matched = ryDir > 0 ? "Right Stick Up" : "Right Stick Down";
            if (matched is null && rxDir != 0 && rxDir != prevRxDir)
                matched = rxDir > 0 ? "Right Stick Right" : "Right Stick Left";

            prevLxDir = lxDir;
            prevLyDir = lyDir;
            prevRxDir = rxDir;
            prevRyDir = ryDir;

            if (matched is not null)
            {
                return matched;
            }
        }

        return null;
    }

    private static async Task<string?> CaptureLinuxJsAsync(CancellationToken ct)
    {
        List<LinuxJsDeviceInfo> devices = SelectPreferredLinuxGamepads(
            EnumerateRawLinuxGamepads(),
            SteamShortcutService.IsRunningInsideGamingMode());
        while (devices.Count == 0 && !ct.IsCancellationRequested)
        {
            await Task.Delay(150, ct).ConfigureAwait(false);
            devices = SelectPreferredLinuxGamepads(
                EnumerateRawLinuxGamepads(),
                SteamShortcutService.IsRunningInsideGamingMode());
        }
        if (devices.Count == 0 || ct.IsCancellationRequested)
        {
            return null;
        }

        using var localCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tasks = devices.Select(dev => CaptureSingleLinuxJsAsync(dev, localCts.Token)).ToList();

        while (tasks.Count > 0)
        {
            Task<string?> finished = await Task.WhenAny(tasks).ConfigureAwait(false);
            tasks.Remove(finished);
            string? result = null;
            try
            {
                result = await finished.ConfigureAwait(false);
            }
            catch
            {
            }

            if (!string.IsNullOrWhiteSpace(result))
            {
                localCts.Cancel();
                return result;
            }
        }

        return null;
    }

    private static async Task<string?> CaptureSingleLinuxJsAsync(LinuxJsDeviceInfo dev, CancellationToken ct)
    {
        var buttons = new bool[24];
        var axes = new short[16];
        var packet = new byte[8];

        using var fs = new FileStream(dev.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        while (!ct.IsCancellationRequested)
        {
            int offset = 0;
            while (offset < 8)
            {
                int n = await fs.ReadAsync(packet, offset, 8 - offset, ct).ConfigureAwait(false);
                if (n <= 0) return null;
                offset += n;
            }

            short value = BitConverter.ToInt16(packet, 4);
            byte type = (byte)(packet[6] & ~0x80);
            byte number = packet[7];
            bool isInit = (packet[6] & 0x80) != 0;

            if (type == 1 && number < buttons.Length)
            {
                bool pressed = value != 0;
                bool wasPressed = buttons[number];
                buttons[number] = pressed;
                if (!isInit && pressed && !wasPressed)
                {
                    string? btnName = dev.IsPlayStation
                        ? number switch
                        {
                            0 => "A",           // Cross
                            1 => "B",           // Circle
                            2 => "Y",           // Triangle
                            3 => "X",           // Square
                            4 => "LB",          // L1
                            5 => "RB",          // R1
                            6 => "LT",          // L2 digital
                            7 => "RT",          // R2 digital
                            8 => "Back / View", // Create / Share
                            9 => "Start",       // Options
                            11 => "LS Click",   // L3
                            12 => "RS Click",   // R3
                            _ => null
                        }
                        : number switch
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
                    if (btnName is not null) return btnName;
                }
            }
            else if (type == 2 && number < axes.Length)
            {
                short prev = axes[number];
                axes[number] = value;
                if (isInit) continue;

                string? axisName = number switch
                {
                    0 => MapStickAxis(prev, value, 20000, "Left Stick Left", "Left Stick Right"),
                    1 => MapStickAxis(prev, value, 20000, "Left Stick Up", "Left Stick Down"),
                    2 => prev <= 0 && value > 0 ? "LT" : null,
                    3 => MapStickAxis(prev, value, 20000, "Right Stick Left", "Right Stick Right"),
                    4 => MapStickAxis(prev, value, 20000, "Right Stick Up", "Right Stick Down"),
                    5 => prev <= 0 && value > 0 ? "RT" : null,
                    6 => MapStickAxis(prev, value, 16000, "D-Pad Left", "D-Pad Right"),
                    7 => MapStickAxis(prev, value, 16000, "D-Pad Up", "D-Pad Down"),
                    _ => null
                };
                if (axisName is not null) return axisName;
            }
        }

        return null;
    }

    private static string? MapStickAxis(short prev, short value, int threshold, string negName, string posName)
    {
        int prevDir = prev < -threshold ? -1 : prev > threshold ? 1 : 0;
        int newDir = value < -threshold ? -1 : value > threshold ? 1 : 0;
        if (newDir == 0 || newDir == prevDir) return null;
        return newDir < 0 ? negName : posName;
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

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int posix_open(string pathname, int flags);

    [DllImport("libc", EntryPoint = "read", SetLastError = true)]
    private static extern nint posix_read(int fd, byte[] buf, nuint count);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int posix_close(int fd);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int posix_ioctl(int fd, nuint request, byte[] argp);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int posix_ioctl(int fd, nuint request, ushort[] argp);

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern uint XInputGetState14(uint dwUserIndex, out XInputState pState);

    [DllImport("xinput9_1_0.dll", EntryPoint = "XInputGetState")]
    private static extern uint XInputGetState910(uint dwUserIndex, out XInputState pState);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputDeviceList(
        [Out] RAWINPUTDEVICELIST[]? pRawInputDeviceList,
        ref uint puiNumDevices,
        uint cbSize);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetRawInputDeviceInfoW(
        IntPtr hDevice,
        uint uiCommand,
        [In, Out] byte[]? pData,
        ref uint pcbSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICELIST
    {
        public IntPtr hDevice;
        public uint dwType;
    }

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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _cts.Dispose();
    }
}
