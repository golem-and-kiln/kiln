using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Golem.Play.Services;

public sealed record SteamShortcutResult(
    bool Success,
    bool AlreadyExisted,
    int ProfilesUpdated,
    bool RestartedSteam,
    string Message);

/// <summary>
/// Registers Golem directly into Steam's per-user binary <c>shortcuts.vdf</c> (Non-Steam Games)
/// so it appears immediately in SteamOS Gaming Mode without requiring Desktop Steam clicks.
/// </summary>
public static class SteamShortcutService
{
    public const string ShortcutAppName = "Golem";

    public static bool IsRunningInsideGamingMode()
    {
        if (!OperatingSystem.IsLinux()) return false;
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GAMESCOPE_WAYLAND_DISPLAY")))
        {
            return true;
        }
        if (string.Equals(Environment.GetEnvironmentVariable("SteamGamepadUI"), "1", StringComparison.Ordinal))
        {
            return true;
        }
        if (string.Equals(Environment.GetEnvironmentVariable("SteamTenfoot"), "1", StringComparison.Ordinal))
        {
            return true;
        }
        return false;
    }

    public static bool HasSteamInstallation()
    {
        return OperatingSystem.IsLinux() && DiscoverSteamUserConfigDirs().Count > 0;
    }

    public static bool IsRegisteredInSteam()
    {
        if (!OperatingSystem.IsLinux()) return false;
        foreach (string configDir in DiscoverSteamUserConfigDirs())
        {
            string vdfPath = Path.Combine(configDir, "shortcuts.vdf");
            if (!File.Exists(vdfPath)) continue;
            try
            {
                VdfMap root = ParseShortcutsFile(vdfPath);
                if (FindGolemShortcutKey(root) is not null)
                {
                    return true;
                }
            }
            catch
            {
            }
        }
        return false;
    }

    public static List<string> DiscoverSteamUserConfigDirs(string? explicitHome = null)
    {
        string home = !string.IsNullOrWhiteSpace(explicitHome)
            ? explicitHome
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
        {
            home = Environment.GetEnvironmentVariable("HOME") ?? "/tmp";
        }

        string[] candidateUserdataRoots =
        [
            Path.Combine(home, ".local", "share", "Steam", "userdata"),
            Path.Combine(home, ".steam", "steam", "userdata"),
            Path.Combine(home, ".steam", "root", "userdata"),
            Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam", "userdata")
        ];

        var seenCanonicalAccounts = new HashSet<string>(StringComparer.Ordinal);
        var configDirs = new List<string>();

        foreach (string root in candidateUserdataRoots)
        {
            if (!Directory.Exists(root)) continue;
            IEnumerable<string> accountDirs;
            try
            {
                accountDirs = Directory.EnumerateDirectories(root);
            }
            catch
            {
                continue;
            }

            foreach (string accDir in accountDirs)
            {
                string folderName = Path.GetFileName(accDir);
                if (!long.TryParse(folderName, NumberStyles.Integer, CultureInfo.InvariantCulture, out long accountId)
                    || accountId <= 0)
                {
                    continue;
                }

                string canonical = ResolveCanonicalPath(accDir);
                if (!seenCanonicalAccounts.Add(canonical))
                {
                    continue;
                }

                configDirs.Add(Path.Combine(canonical, "config"));
            }
        }

        return configDirs;
    }

    private static string ResolveCanonicalPath(string path)
    {
        try
        {
            var di = new DirectoryInfo(path);
            FileSystemInfo? target = di.ResolveLinkTarget(returnFinalTarget: true);
            string resolved = target?.FullName ?? di.FullName;
            return Path.GetFullPath(resolved).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    public static async Task<SteamShortcutResult> AddGolemPlayToSteamAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsLinux())
        {
            return new SteamShortcutResult(
                false,
                false,
                0,
                false,
                "Steam shortcut registration is only needed on SteamOS / Linux.");
        }

        var desktopReg = LinuxDesktopIntegrationService.EnsureRegistered(createDesktopShortcut: true);

        string appDir = Path.GetFullPath(AppContext.BaseDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string launchScript = File.Exists(Path.Combine(appDir, "launch_golem.sh"))
            ? Path.Combine(appDir, "launch_golem.sh")
            : Path.Combine(appDir, "launch_golem_play.sh");
        string exeBinary = File.Exists(Path.Combine(appDir, "Golem"))
            ? Path.Combine(appDir, "Golem")
            : Path.Combine(appDir, "Golem.Play");
        string execTarget = File.Exists(launchScript) ? launchScript : exeBinary;
        if (!File.Exists(execTarget))
        {
            return new SteamShortcutResult(
                false,
                false,
                0,
                false,
                $"Could not locate Golem launcher in '{appDir}'.");
        }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
        {
            home = Environment.GetEnvironmentVariable("HOME") ?? "/tmp";
        }

        string iconPath = Path.Combine(home, ".local", "share", "icons", "hicolor", "256x256", "apps", "golem.png");
        if (!File.Exists(iconPath))
        {
            string bundledIcon = File.Exists(Path.Combine(appDir, "golem.png"))
                ? Path.Combine(appDir, "golem.png")
                : Path.Combine(appDir, "golem-play.png");
            iconPath = File.Exists(bundledIcon) ? bundledIcon : "";
        }

        List<string> configDirs = DiscoverSteamUserConfigDirs(home);
        if (configDirs.Count == 0)
        {
            string hint = desktopReg.Success
                ? $"Registered desktop entry at {desktopReg.DesktopFilePath}, but no Steam userdata profile was found yet. Sign into Steam once and try Add Steam Shortcut again."
                : "No Steam userdata profile folder found under ~/.local/share/Steam/userdata.";
            return new SteamShortcutResult(false, false, 0, false, hint);
        }

        bool gamingMode = IsRunningInsideGamingMode();
        if (gamingMode && IsRegisteredInSteam())
        {
            return new SteamShortcutResult(
                true,
                AlreadyExisted: true,
                ProfilesUpdated: configDirs.Count,
                RestartedSteam: false,
                Message: "Golem is already added to Steam Non-Steam Games.");
        }

        bool steamWasRunning = IsSteamProcessRunning();
        bool restartedSteam = false;
        if (!gamingMode && steamWasRunning)
        {
            await ShutdownSteamGracefullyAsync(ct).ConfigureAwait(false);
        }

        int updated = 0;
        bool anyExisted = false;
        List<string> errors = [];

        foreach (string configDir in configDirs)
        {
            ct.ThrowIfCancellationRequested();
            string vdfPath = Path.Combine(configDir, "shortcuts.vdf");
            try
            {
                var (existed, _, _) = UpsertShortcutInVdfFile(
                    vdfPath,
                    ShortcutAppName,
                    execTarget,
                    appDir,
                    iconPath);
                anyExisted |= existed;
                updated++;
            }
            catch (Exception ex)
            {
                errors.Add($"{configDir}: {ex.Message}");
            }
        }

        if (!gamingMode && steamWasRunning && updated > 0)
        {
            restartedSteam = TryRelaunchSteamSilent();
        }

        if (updated == 0)
        {
            string errDetail = errors.Count > 0 ? string.Join("; ", errors) : "Unable to update Steam shortcuts.vdf.";
            return new SteamShortcutResult(false, false, 0, restartedSteam, errDetail);
        }

        string msg;
        if (gamingMode)
        {
            msg = "Added Golem to Steam Non-Steam Games! Switch to Desktop Mode or reboot once if Gaming Mode does not refresh it immediately.";
        }
        else if (restartedSteam)
        {
            msg = anyExisted
                ? "Updated Golem in Steam Non-Steam Games and refreshed Steam. It will now appear in Gaming Mode!"
                : "Added Golem to Steam Non-Steam Games and refreshed Steam. It is ready for Gaming Mode!";
        }
        else
        {
            msg = anyExisted
                ? "Updated Golem in Steam Non-Steam Games. Return to Gaming Mode or open Steam to launch it!"
                : "Added Golem to Steam Non-Steam Games! Return to Gaming Mode to find Golem in your Library.";
        }

        return new SteamShortcutResult(true, anyExisted, updated, restartedSteam, msg);
    }

    internal static (bool AlreadyExisted, uint AppId, int TotalShortcuts) UpsertShortcutInVdfFile(
        string vdfPath,
        string appName,
        string exePath,
        string startDir,
        string iconPath)
    {
        string? configDir = Path.GetDirectoryName(vdfPath);
        if (!string.IsNullOrWhiteSpace(configDir))
        {
            Directory.CreateDirectory(configDir);
        }

        if (File.Exists(vdfPath))
        {
            try
            {
                File.Copy(vdfPath, vdfPath + ".golem.bak", overwrite: true);
            }
            catch
            {
            }
        }

        VdfMap root = ParseShortcutsFile(vdfPath);
        VdfMap shortcutsMap = EnsureRootShortcutsMap(root);

        string quotedExe = $"\"{exePath.Trim('\"')}\"";
        string quotedStartDir = $"\"{startDir.Trim('\"')}\"";
        uint appId = ComputeShortcutAppId(quotedExe, appName);

        string? existingKey = FindGolemShortcutKey(root);
        bool existed = existingKey is not null;

        if (existingKey is not null && shortcutsMap.TryGetMap(existingKey, out VdfMap? existingEntry) && existingEntry is not null)
        {
            ApplyGolemShortcutFields(existingEntry, appId, appName, quotedExe, quotedStartDir, iconPath);
        }
        else
        {
            string nextKey = GetNextShortcutIndexKey(shortcutsMap);
            var entry = new VdfMap();
            ApplyGolemShortcutFields(entry, appId, appName, quotedExe, quotedStartDir, iconPath);
            shortcutsMap.Set(nextKey, VdfNode.FromMap(entry));
        }

        byte[] serialized = SerializeVdfRoot(root);
        string tmpPath = vdfPath + ".tmp." + Guid.NewGuid().ToString("N")[..6];
        File.WriteAllBytes(tmpPath, serialized);
        File.Move(tmpPath, vdfPath, overwrite: true);

        if (!string.IsNullOrWhiteSpace(configDir) && !string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath))
        {
            TryPopulateGridArtwork(configDir, appId, iconPath);
        }

        return (existed, appId, shortcutsMap.Count);
    }

    private static void TryPopulateGridArtwork(string configDir, uint appId, string iconPath)
    {
        try
        {
            string gridDir = Path.Combine(configDir, "grid");
            Directory.CreateDirectory(gridDir);
            string idText = appId.ToString(CultureInfo.InvariantCulture);
            string portrait = Path.Combine(gridDir, $"{idText}p.png");
            string landscape = Path.Combine(gridDir, $"{idText}.png");
            if (!File.Exists(portrait))
            {
                File.Copy(iconPath, portrait, overwrite: false);
            }
            if (!File.Exists(landscape))
            {
                File.Copy(iconPath, landscape, overwrite: false);
            }
        }
        catch
        {
        }
    }

    internal static uint ComputeShortcutAppId(string quotedExe, string appName)
    {
        byte[] payload = Encoding.UTF8.GetBytes(quotedExe + appName);
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in payload)
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1u) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }
        crc ^= 0xFFFFFFFFu;
        return crc | 0x80000000u;
    }

    private static VdfMap EnsureRootShortcutsMap(VdfMap root)
    {
        if (root.TryGetMap("shortcuts", out VdfMap? existing) && existing is not null)
        {
            return existing;
        }
        var created = new VdfMap();
        root.Set("shortcuts", VdfNode.FromMap(created));
        return created;
    }

    private static string? FindGolemShortcutKey(VdfMap root)
    {
        if (!root.TryGetMap("shortcuts", out VdfMap? shortcuts) || shortcuts is null)
        {
            return null;
        }

        foreach (VdfEntry kv in shortcuts.Entries)
        {
            if (kv.Node.Type != VdfValueType.Map || kv.Node.MapValue is null) continue;
            string? appName = kv.Node.MapValue.GetString("AppName") ?? kv.Node.MapValue.GetString("appname");
            if (string.Equals(appName?.Trim(), ShortcutAppName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(appName?.Trim(), "Golem Play", StringComparison.OrdinalIgnoreCase))
            {
                return kv.Key;
            }
            string? exe = kv.Node.MapValue.GetString("Exe") ?? kv.Node.MapValue.GetString("exe");
            if (!string.IsNullOrWhiteSpace(exe)
                && (exe.Contains("Golem.Play", StringComparison.OrdinalIgnoreCase)
                    || exe.Contains("launch_golem_play.sh", StringComparison.OrdinalIgnoreCase)
                    || exe.Contains("launch_golem.sh", StringComparison.OrdinalIgnoreCase)
                    || exe.EndsWith("/Golem\"", StringComparison.OrdinalIgnoreCase)
                    || exe.EndsWith("/Golem", StringComparison.OrdinalIgnoreCase)))
            {
                return kv.Key;
            }
        }
        return null;
    }

    private static string GetNextShortcutIndexKey(VdfMap shortcutsMap)
    {
        int next = 0;
        foreach (VdfEntry kv in shortcutsMap.Entries)
        {
            if (int.TryParse(kv.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx) && idx >= next)
            {
                next = idx + 1;
            }
        }
        return next.ToString(CultureInfo.InvariantCulture);
    }

    private static void ApplyGolemShortcutFields(
        VdfMap entry,
        uint appId,
        string appName,
        string quotedExe,
        string quotedStartDir,
        string iconPath)
    {
        entry.Set("appid", VdfNode.FromInt32(unchecked((int)appId)));
        entry.Set("AppName", VdfNode.FromString(appName));
        entry.Set("Exe", VdfNode.FromString(quotedExe));
        entry.Set("StartDir", VdfNode.FromString(quotedStartDir));
        entry.Set("icon", VdfNode.FromString(iconPath));
        entry.EnsureString("ShortcutPath", "");
        entry.EnsureString("LaunchOptions", "");
        entry.Set("IsHidden", VdfNode.FromInt32(0));
        entry.Set("AllowDesktopConfig", VdfNode.FromInt32(1));
        entry.Set("AllowOverlay", VdfNode.FromInt32(1));
        entry.EnsureInt32("OpenVR", 0);
        entry.EnsureInt32("Devkit", 0);
        entry.EnsureString("DevkitGameID", "");
        entry.EnsureInt32("DevkitOverrideAppID", 0);
        entry.EnsureInt32("LastPlayTime", 0);
        entry.EnsureString("FlatpakAppID", "");
        entry.EnsureMap("tags");
    }

    internal static VdfMap ParseShortcutsFile(string vdfPath)
    {
        if (!File.Exists(vdfPath))
        {
            var emptyRoot = new VdfMap();
            emptyRoot.Set("shortcuts", VdfNode.FromMap(new VdfMap()));
            return emptyRoot;
        }

        byte[] data = File.ReadAllBytes(vdfPath);
        if (data.Length == 0)
        {
            var emptyRoot = new VdfMap();
            emptyRoot.Set("shortcuts", VdfNode.FromMap(new VdfMap()));
            return emptyRoot;
        }

        int pos = 0;
        return ReadVdfMap(data, ref pos);
    }

    internal static byte[] SerializeVdfRoot(VdfMap root)
    {
        using var ms = new MemoryStream();
        WriteVdfMap(ms, root);
        return ms.ToArray();
    }

    private static VdfMap ReadVdfMap(byte[] data, ref int pos)
    {
        var map = new VdfMap();
        while (pos < data.Length)
        {
            byte typeByte = data[pos++];
            if (typeByte == (byte)VdfValueType.EndOfMap)
            {
                break;
            }

            string key = ReadNullTerminatedUtf8(data, ref pos);
            VdfValueType valueType = (VdfValueType)typeByte;
            switch (valueType)
            {
                case VdfValueType.Map:
                    map.Set(key, VdfNode.FromMap(ReadVdfMap(data, ref pos)));
                    break;
                case VdfValueType.String:
                    map.Set(key, VdfNode.FromString(ReadNullTerminatedUtf8(data, ref pos)));
                    break;
                case VdfValueType.Int32:
                    map.Set(key, VdfNode.FromInt32(ReadInt32LE(data, ref pos)));
                    break;
                case VdfValueType.Float32:
                case VdfValueType.Pointer:
                case VdfValueType.Color:
                    map.Set(key, VdfNode.FromRaw(valueType, ReadBytes(data, ref pos, 4)));
                    break;
                case VdfValueType.WideString:
                    map.Set(key, VdfNode.FromRaw(valueType, ReadNullTerminatedUtf16Bytes(data, ref pos)));
                    break;
                case VdfValueType.UInt64:
                    map.Set(key, VdfNode.FromRaw(valueType, ReadBytes(data, ref pos, 8)));
                    break;
                default:
                    throw new InvalidDataException($"Unsupported binary VDF field type 0x{typeByte:X2} for key '{key}'.");
            }
        }
        return map;
    }

    private static void WriteVdfMap(Stream stream, VdfMap map)
    {
        foreach (VdfEntry entry in map.Entries)
        {
            stream.WriteByte((byte)entry.Node.Type);
            WriteNullTerminatedUtf8(stream, entry.Key);

            switch (entry.Node.Type)
            {
                case VdfValueType.Map:
                    WriteVdfMap(stream, entry.Node.MapValue ?? new VdfMap());
                    break;
                case VdfValueType.String:
                    WriteNullTerminatedUtf8(stream, entry.Node.StringValue ?? "");
                    break;
                case VdfValueType.Int32:
                    Span<byte> intBuf = stackalloc byte[4];
                    BinaryPrimitives.WriteInt32LittleEndian(intBuf, entry.Node.Int32Value);
                    stream.Write(intBuf);
                    break;
                default:
                    if (entry.Node.RawBytes is not null)
                    {
                        stream.Write(entry.Node.RawBytes);
                    }
                    break;
            }
        }
        stream.WriteByte((byte)VdfValueType.EndOfMap);
    }

    private static string ReadNullTerminatedUtf8(byte[] data, ref int pos)
    {
        int start = pos;
        while (pos < data.Length && data[pos] != 0)
        {
            pos++;
        }
        string text = Encoding.UTF8.GetString(data, start, pos - start);
        if (pos < data.Length && data[pos] == 0)
        {
            pos++;
        }
        return text;
    }

    private static void WriteNullTerminatedUtf8(Stream stream, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        stream.Write(bytes, 0, bytes.Length);
        stream.WriteByte(0);
    }

    private static int ReadInt32LE(byte[] data, ref int pos)
    {
        if (pos + 4 > data.Length)
        {
            throw new EndOfStreamException("Unexpected EOF reading VDF Int32.");
        }
        int val = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos, 4));
        pos += 4;
        return val;
    }

    private static byte[] ReadBytes(byte[] data, ref int pos, int count)
    {
        if (pos + count > data.Length)
        {
            throw new EndOfStreamException($"Unexpected EOF reading {count} VDF bytes.");
        }
        byte[] slice = data.AsSpan(pos, count).ToArray();
        pos += count;
        return slice;
    }

    private static byte[] ReadNullTerminatedUtf16Bytes(byte[] data, ref int pos)
    {
        int start = pos;
        while (pos + 1 < data.Length)
        {
            if (data[pos] == 0 && data[pos + 1] == 0)
            {
                pos += 2;
                return data.AsSpan(start, pos - start).ToArray();
            }
            pos += 2;
        }
        throw new EndOfStreamException("Unexpected EOF reading VDF WideString.");
    }

    private static bool IsSteamProcessRunning()
    {
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            foreach (string procDir in Directory.EnumerateDirectories("/proc"))
            {
                string pidName = Path.GetFileName(procDir);
                if (!int.TryParse(pidName, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                {
                    continue;
                }
                string commPath = Path.Combine(procDir, "comm");
                if (!File.Exists(commPath)) continue;
                string comm = File.ReadAllText(commPath).Trim();
                if (string.Equals(comm, "steam", StringComparison.Ordinal))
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

    private static async Task ShutdownSteamGracefullyAsync(CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "steam",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-shutdown");
            using Process? p = Process.Start(psi);
        }
        catch
        {
            return;
        }

        DateTime deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            if (!IsSteamProcessRunning())
            {
                await Task.Delay(300, ct).ConfigureAwait(false);
                return;
            }
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
    }

    private static bool TryRelaunchSteamSilent()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "nohup",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("steam");
            psi.ArgumentList.Add("-silent");
            using Process? proc = Process.Start(psi);
            return proc is not null;
        }
        catch
        {
            try
            {
                var fallback = new ProcessStartInfo
                {
                    FileName = "steam",
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                fallback.ArgumentList.Add("-silent");
                using Process? p2 = Process.Start(fallback);
                return p2 is not null;
            }
            catch
            {
                return false;
            }
        }
    }

    internal enum VdfValueType : byte
    {
        Map = 0x00,
        String = 0x01,
        Int32 = 0x02,
        Float32 = 0x03,
        Pointer = 0x04,
        WideString = 0x05,
        Color = 0x06,
        UInt64 = 0x07,
        EndOfMap = 0x08
    }

    internal sealed class VdfEntry
    {
        public string Key { get; }
        public VdfNode Node { get; set; }

        public VdfEntry(string key, VdfNode node)
        {
            Key = key;
            Node = node;
        }
    }

    internal sealed class VdfNode
    {
        public VdfValueType Type { get; }
        public VdfMap? MapValue { get; }
        public string? StringValue { get; }
        public int Int32Value { get; }
        public byte[]? RawBytes { get; }

        private VdfNode(VdfValueType type, VdfMap? mapValue = null, string? stringValue = null, int int32Value = 0, byte[]? rawBytes = null)
        {
            Type = type;
            MapValue = mapValue;
            StringValue = stringValue;
            Int32Value = int32Value;
            RawBytes = rawBytes;
        }

        public static VdfNode FromMap(VdfMap map) => new(VdfValueType.Map, mapValue: map);
        public static VdfNode FromString(string s) => new(VdfValueType.String, stringValue: s);
        public static VdfNode FromInt32(int i) => new(VdfValueType.Int32, int32Value: i);
        public static VdfNode FromRaw(VdfValueType type, byte[] raw) => new(type, rawBytes: raw);
    }

    internal sealed class VdfMap
    {
        private readonly List<VdfEntry> _entries = [];

        public IReadOnlyList<VdfEntry> Entries => _entries;
        public int Count => _entries.Count;

        public bool TryGetNode(string key, out VdfNode? node)
        {
            foreach (VdfEntry e in _entries)
            {
                if (string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    node = e.Node;
                    return true;
                }
            }
            node = null;
            return false;
        }

        public bool TryGetMap(string key, out VdfMap? map)
        {
            if (TryGetNode(key, out VdfNode? node) && node?.Type == VdfValueType.Map)
            {
                map = node.MapValue;
                return true;
            }
            map = null;
            return false;
        }

        public string? GetString(string key)
            => TryGetNode(key, out VdfNode? node) && node?.Type == VdfValueType.String ? node.StringValue : null;

        public void Set(string key, VdfNode node)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                if (string.Equals(_entries[i].Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    _entries[i].Node = node;
                    return;
                }
            }
            _entries.Add(new VdfEntry(key, node));
        }

        public void EnsureString(string key, string defaultValue)
        {
            if (!TryGetNode(key, out _)) Set(key, VdfNode.FromString(defaultValue));
        }

        public void EnsureInt32(string key, int defaultValue)
        {
            if (!TryGetNode(key, out _)) Set(key, VdfNode.FromInt32(defaultValue));
        }

        public void EnsureMap(string key)
        {
            if (!TryGetMap(key, out _)) Set(key, VdfNode.FromMap(new VdfMap()));
        }
    }
}
