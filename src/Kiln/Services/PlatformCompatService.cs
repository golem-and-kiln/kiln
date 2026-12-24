using System.Diagnostics;
using System.Text.RegularExpressions;
using DecompObserver.Models;

namespace DecompObserver.Services;

/// <summary>
/// Bidirectional cross-OS path translation for dual-boot / shared-drive workspaces
/// (e.g., Windows <c>R:\Golem and Kiln\...</c> &lt;-&gt; Linux <c>/run/media/andy/VAULT/Golem and Kiln/...</c>).
/// </summary>
public static class CrossOsPath
{
    public static string OsTag => OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "macos" : "linux";

    private static readonly Regex WinDrivePathRegex = new(@"^([A-Za-z]):[\\/](.*)$", RegexOptions.Compiled);
    private static readonly Regex LinuxMountPathRegex = new(@"^/(?:(?:var/)?run/media/[^/]+/[^/]+|media/[^/]+/[^/]+|(?:var/)?mnt/[^/]+|Volumes/[^/]+)(?:/(.*))?$", RegexOptions.Compiled);

    private static readonly string[] KnownKilnSubdirs =
    [
        "roms/", "semantic/", "pc port/", "reference_library/", "toolchain/", "userdata/", "blueprints/", "vault/"
    ];

    private static readonly HashSet<string> HardlinkCapableLinuxFs = new(StringComparer.OrdinalIgnoreCase)
    {
        "ext2", "ext3", "ext4", "btrfs", "xfs", "f2fs", "zfs", "ntfs", "ntfs3", "fuseblk", "tmpfs", "reiserfs", "jfs"
    };

    public static string NormalizeSeparators(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        return OperatingSystem.IsWindows()
            ? path.Replace('/', Path.DirectorySeparatorChar)
            : path.Replace('\\', Path.DirectorySeparatorChar);
    }

    public static (string? MountRoot, string? InferredWinDrive) ResolveSharedDriveRoots(
        string golemRoot,
        IEnumerable<string?>? sampleStoredPaths = null)
    {
        if (string.IsNullOrWhiteSpace(golemRoot))
        {
            return (null, null);
        }

        string fullGolem = Path.GetFullPath(golemRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

        if (OperatingSystem.IsWindows())
        {
            string? driveRoot = Path.GetPathRoot(fullGolem);
            if (!string.IsNullOrWhiteSpace(driveRoot) && driveRoot.Length >= 2 && driveRoot[1] == ':')
            {
                return (driveRoot, driveRoot[..2]);
            }
            return (null, null);
        }

        string? mountRoot = FindLinuxMountRoot(fullGolem);
        if (string.IsNullOrWhiteSpace(mountRoot))
        {
            // Fallback: walk up to the parent of "Golem and Kiln" or "Kiln"
            DirectoryInfo? dir = new(fullGolem);
            for (int i = 0; i < 6 && dir is not null; i++, dir = dir.Parent)
            {
                if (string.Equals(dir.Name, "Golem and Kiln", StringComparison.OrdinalIgnoreCase) && dir.Parent is not null)
                {
                    mountRoot = dir.Parent.FullName;
                    break;
                }
            }
        }

        string? inferredDrive = null;
        if (sampleStoredPaths is not null && !string.IsNullOrWhiteSpace(mountRoot))
        {
            string mountPrefix = mountRoot.TrimEnd('/') + "/";
            string relGolem = fullGolem.StartsWith(mountPrefix, StringComparison.Ordinal)
                ? fullGolem[mountPrefix.Length..].Trim('/')
                : "";
            string relHub = "";
            if (!string.IsNullOrEmpty(relGolem))
            {
                int lastSlash = relGolem.LastIndexOf('/');
                relHub = lastSlash > 0 ? relGolem[..lastSlash] : "";
            }

            foreach (string? raw in sampleStoredPaths)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                Match m = WinDrivePathRegex.Match(raw.Trim());
                if (!m.Success) continue;
                string drive = m.Groups[1].Value.ToUpperInvariant() + ":";
                string rest = m.Groups[2].Value.Replace('\\', '/').Trim('/');
                if ((!string.IsNullOrEmpty(relGolem) && rest.StartsWith(relGolem, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrEmpty(relHub) && rest.StartsWith(relHub, StringComparison.OrdinalIgnoreCase)))
                {
                    inferredDrive = drive;
                    break;
                }
                string candidate = Path.Combine(mountRoot, rest);
                if (File.Exists(candidate) || Directory.Exists(candidate))
                {
                    inferredDrive ??= drive;
                }
            }
        }

        return (mountRoot, inferredDrive);
    }

    public static bool IsForeignOsRootedPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return false;
        string trimmed = rawPath.Trim();
        return OperatingSystem.IsWindows()
            ? trimmed.StartsWith('/')
            : WinDrivePathRegex.IsMatch(trimmed);
    }

    public static string? TranslateForCurrentOs(
        string? rawPath,
        string golemRoot,
        string? inferredWinDrive = null,
        string? mountRootOverride = null)
    {
        if (string.IsNullOrWhiteSpace(rawPath) || string.IsNullOrWhiteSpace(golemRoot)) return rawPath;
        string trimmed = rawPath.Trim();

        string fullGolem = Path.GetFullPath(golemRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        string golemName = Path.GetFileName(fullGolem);
        string? hubRoot = Path.GetDirectoryName(fullGolem);
        string? hubName = string.IsNullOrWhiteSpace(hubRoot) ? null : Path.GetFileName(hubRoot);

        // Optional portable tokens: ${KILN}/... and ${HUB}/...
        if (trimmed.Equals("${KILN}", StringComparison.OrdinalIgnoreCase))
        {
            return fullGolem;
        }
        if (trimmed.StartsWith("${KILN}/", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("${KILN}\\", StringComparison.OrdinalIgnoreCase))
        {
            string rel = trimmed["${KILN}".Length..].TrimStart('/', '\\');
            return string.IsNullOrEmpty(rel) ? fullGolem : Path.Combine(fullGolem, NormalizeSeparators(rel));
        }
        if (!string.IsNullOrWhiteSpace(hubRoot))
        {
            if (trimmed.Equals("${HUB}", StringComparison.OrdinalIgnoreCase))
            {
                return hubRoot;
            }
            if (trimmed.StartsWith("${HUB}/", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("${HUB}\\", StringComparison.OrdinalIgnoreCase))
            {
                string rel = trimmed["${HUB}".Length..].TrimStart('/', '\\');
                return string.IsNullOrEmpty(rel) ? hubRoot : Path.Combine(hubRoot, NormalizeSeparators(rel));
            }
        }

        bool isForeignOsPath = IsForeignOsRootedPath(trimmed);
        if (!isForeignOsPath && (File.Exists(trimmed) || Directory.Exists(trimmed)))
        {
            return rawPath;
        }

        // Smart hub-anchor and kiln-anchor re-anchoring (handles Windows <-> Linux,
        // different Windows drive letters, and different Linux mount points, including
        // not-yet-created subdirectories).
        string normRaw = trimmed.Replace('\\', '/');
        if (!string.IsNullOrWhiteSpace(hubRoot) && !string.IsNullOrWhiteSpace(hubName))
        {
            string hubToken = "/" + hubName + "/";
            int hubIdx = normRaw.IndexOf(hubToken, StringComparison.OrdinalIgnoreCase);
            if (hubIdx >= 0)
            {
                string tail = normRaw[(hubIdx + hubToken.Length)..].TrimStart('/');
                return string.IsNullOrEmpty(tail)
                    ? hubRoot
                    : Path.Combine(hubRoot, NormalizeSeparators(tail));
            }
            string hubSuffix = "/" + hubName;
            if (normRaw.TrimEnd('/').EndsWith(hubSuffix, StringComparison.OrdinalIgnoreCase))
            {
                return hubRoot;
            }
        }
        else if (!string.IsNullOrWhiteSpace(golemName))
        {
            string kilnToken = "/" + golemName + "/";
            int kilnIdx = normRaw.IndexOf(kilnToken, StringComparison.OrdinalIgnoreCase);
            if (kilnIdx >= 0)
            {
                string tail = normRaw[(kilnIdx + kilnToken.Length)..].TrimStart('/');
                bool isKnownKilnChild = tail.Equals("golem_workspace.json", StringComparison.OrdinalIgnoreCase)
                    || KnownKilnSubdirs.Any(d => tail.StartsWith(d, StringComparison.OrdinalIgnoreCase));
                if (isKnownKilnChild)
                {
                    return Path.Combine(fullGolem, NormalizeSeparators(tail));
                }
            }
        }

        if (!OperatingSystem.IsWindows())
        {
            string? mountRoot = !string.IsNullOrWhiteSpace(mountRootOverride)
                ? mountRootOverride
                : ResolveSharedDriveRoots(golemRoot).MountRoot;
            if (string.IsNullOrWhiteSpace(mountRoot)) return rawPath;

            Match m = WinDrivePathRegex.Match(trimmed);
            if (m.Success)
            {
                string drive = m.Groups[1].Value.ToUpperInvariant() + ":";
                string rest = m.Groups[2].Value.Replace('\\', '/').TrimStart('/');

                string candidate = string.IsNullOrEmpty(rest)
                    ? mountRoot
                    : Path.Combine(mountRoot, rest);

                bool driveMatches = !string.IsNullOrWhiteSpace(inferredWinDrive)
                    && string.Equals(drive, inferredWinDrive, StringComparison.OrdinalIgnoreCase);

                if (driveMatches || File.Exists(candidate) || Directory.Exists(candidate))
                {
                    return candidate;
                }

                string? parent = Path.GetDirectoryName(candidate);
                if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
                {
                    return candidate;
                }

                return rawPath;
            }

            Match lm = LinuxMountPathRegex.Match(trimmed);
            if (lm.Success)
            {
                string normMount = mountRoot.TrimEnd('/');
                if (!normRaw.Equals(normMount, StringComparison.Ordinal)
                    && !normRaw.StartsWith(normMount + "/", StringComparison.Ordinal))
                {
                    string rest = (lm.Groups[1].Value ?? "").TrimStart('/');
                    string candidate = string.IsNullOrEmpty(rest)
                        ? mountRoot
                        : Path.Combine(mountRoot, rest);
                    if (File.Exists(candidate) || Directory.Exists(candidate))
                    {
                        return candidate;
                    }
                    string? parent = Path.GetDirectoryName(candidate);
                    if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
                    {
                        return candidate;
                    }
                }
            }

            return rawPath;
        }
        else
        {
            string? winRoot = !string.IsNullOrWhiteSpace(mountRootOverride)
                ? mountRootOverride
                : Path.GetPathRoot(fullGolem);
            if (string.IsNullOrWhiteSpace(winRoot)) return rawPath;

            Match m = LinuxMountPathRegex.Match(trimmed);
            if (m.Success)
            {
                string rest = (m.Groups[1].Value ?? "").Replace('/', '\\').TrimStart('\\');
                string candidate = string.IsNullOrEmpty(rest)
                    ? winRoot
                    : Path.Combine(winRoot, rest);

                if (File.Exists(candidate) || Directory.Exists(candidate))
                {
                    return candidate;
                }

                string? parent = Path.GetDirectoryName(candidate);
                if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
                {
                    return candidate;
                }

                return rawPath;
            }

            Match wm = WinDrivePathRegex.Match(trimmed);
            if (wm.Success)
            {
                string drive = wm.Groups[1].Value.ToUpperInvariant() + ":";
                string currentDrive = winRoot.TrimEnd('\\', '/');
                if (!string.Equals(drive, currentDrive, StringComparison.OrdinalIgnoreCase))
                {
                    string rest = wm.Groups[2].Value.Replace('/', '\\').TrimStart('\\');
                    string candidate = string.IsNullOrEmpty(rest)
                        ? winRoot
                        : Path.Combine(winRoot, rest);

                    if (File.Exists(candidate) || Directory.Exists(candidate))
                    {
                        return candidate;
                    }

                    string? parent = Path.GetDirectoryName(candidate);
                    if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
                    {
                        return candidate;
                    }
                }
            }

            return rawPath;
        }
    }

    public static void TranslateWorkspaceConfig(GolemWorkspaceConfig cfg, string golemRoot)
    {
        if (cfg is null || string.IsNullOrWhiteSpace(golemRoot)) return;

        var samples = new List<string?>();
        foreach (ConnectedRomEntry r in cfg.ConnectedRoms)
        {
            samples.Add(r.SemanticDir);
            samples.Add(r.PcPortDir);
            samples.Add(r.RomFilePath);
            samples.Add(r.SourceFolderPath);
        }
        foreach (ModProjectEntry m in cfg.ModProjects)
        {
            samples.Add(m.WorkspaceRoot);
            samples.Add(m.DecompPath);
        }
        foreach (ConnectedProjectEntry p in cfg.ConnectedProjects)
        {
            samples.Add(p.RootPath);
        }

        (string? mountRoot, string? winDrive) = ResolveSharedDriveRoots(golemRoot, samples);

        string? T(string? p) => TranslateForCurrentOs(p, golemRoot, winDrive, mountRoot);

        cfg.DefaultWorkspaceRoot = T(cfg.DefaultWorkspaceRoot);
        cfg.LastModParentFolder = T(cfg.LastModParentFolder);

        foreach (RomSourceFolderEntry f in cfg.RomSourceFolders)
        {
            f.Path = T(f.Path) ?? f.Path;
        }

        foreach (ConnectedRomEntry r in cfg.ConnectedRoms)
        {
            r.RomFilePath = T(r.RomFilePath) ?? r.RomFilePath;
            r.OriginalSourcePath = T(r.OriginalSourcePath) ?? r.OriginalSourcePath;
            r.SourceFolderPath = T(r.SourceFolderPath) ?? r.SourceFolderPath;
            r.SemanticDir = T(r.SemanticDir) ?? r.SemanticDir;
            r.PcPortDir = T(r.PcPortDir) ?? r.PcPortDir;
            if (r.CompanionFiles is { Count: > 0 })
            {
                for (int i = 0; i < r.CompanionFiles.Count; i++)
                {
                    r.CompanionFiles[i] = T(r.CompanionFiles[i]) ?? r.CompanionFiles[i];
                }
            }
        }

        foreach (WatchedRootEntry w in cfg.WatchedRoots)
        {
            w.Path = T(w.Path) ?? w.Path;
        }

        foreach (ConnectedProjectEntry p in cfg.ConnectedProjects)
        {
            p.RootPath = T(p.RootPath) ?? p.RootPath;
            if (p.Slots is not null)
            {
                p.Slots.RetailMedia = T(p.Slots.RetailMedia);
                p.Slots.Recomp = T(p.Slots.Recomp);
                p.Slots.Decomp = T(p.Slots.Decomp);
                p.Slots.Port = T(p.Slots.Port);
                p.Slots.Progress = T(p.Slots.Progress);
            }
        }

        foreach (ReferenceLibraryLinkEntry rf in cfg.ReferenceFolders)
        {
            rf.Path = T(rf.Path) ?? rf.Path;
        }

        foreach (CommunityPortEntry cp in cfg.CommunityPorts)
        {
            cp.InstallPath = T(cp.InstallPath) ?? cp.InstallPath;
            cp.SourceRepoPath = T(cp.SourceRepoPath);
            cp.AttachedDecompPath = T(cp.AttachedDecompPath);
        }

        foreach (ModProjectEntry m in cfg.ModProjects)
        {
            m.WorkspaceRoot = T(m.WorkspaceRoot) ?? m.WorkspaceRoot;
            m.VanillaPath = T(m.VanillaPath) ?? m.VanillaPath;
            m.ModdedPath = T(m.ModdedPath) ?? m.ModdedPath;
            m.WorkshopPath = T(m.WorkshopPath) ?? m.WorkshopPath;
            m.DecompPath = T(m.DecompPath);
            m.PortSourcePath = T(m.PortSourcePath);
            m.ReferenceSdkPath = T(m.ReferenceSdkPath);
        }

        foreach (CustomToolchainItem ct in cfg.CustomToolchainItems)
        {
            ct.LocalPath = T(ct.LocalPath) ?? ct.LocalPath;
        }
    }

    public static bool AreOnSameHardlinkVolumeLinux(string pathA, string pathB)
    {
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            var mounts = ReadLinuxMounts();
            if (mounts.Count == 0) return false;
            string fullA = Path.GetFullPath(pathA);
            string fullB = Path.GetFullPath(pathB);
            (string MountPoint, string FsType)? mA = FindBestMount(mounts, fullA);
            (string MountPoint, string FsType)? mB = FindBestMount(mounts, fullB);
            if (mA is null || mB is null) return false;
            if (!string.Equals(mA.Value.MountPoint, mB.Value.MountPoint, StringComparison.Ordinal)) return false;
            return HardlinkCapableLinuxFs.Contains(mA.Value.FsType);
        }
        catch
        {
            return false;
        }
    }

    private static string? FindLinuxMountRoot(string fullPath)
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            var mounts = ReadLinuxMounts();
            var best = FindBestMount(mounts, fullPath);
            if (best is not null && best.Value.MountPoint != "/")
            {
                return best.Value.MountPoint;
            }
        }
        catch { }
        return null;
    }

    private static List<(string MountPoint, string FsType)> ReadLinuxMounts()
    {
        var list = new List<(string MountPoint, string FsType)>();
        const string mountsPath = "/proc/mounts";
        if (!File.Exists(mountsPath)) return list;

        foreach (string line in File.ReadLines(mountsPath))
        {
            string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3) continue;
            string mp = parts[1].Replace(@"\040", " ").Replace(@"\011", "\t");
            string fs = parts[2];
            list.Add((mp, fs));
        }
        return list;
    }

    private static (string MountPoint, string FsType)? FindBestMount(
        List<(string MountPoint, string FsType)> mounts,
        string fullPath)
    {
        (string MountPoint, string FsType)? best = null;
        int bestLen = -1;
        foreach (var m in mounts)
        {
            string mp = m.MountPoint;
            bool matches = mp == "/"
                ? fullPath.StartsWith('/')
                : fullPath.Equals(mp, StringComparison.Ordinal) || fullPath.StartsWith(mp.TrimEnd('/') + "/", StringComparison.Ordinal);
            if (matches && mp.Length > bestLen)
            {
                best = m;
                bestLen = mp.Length;
            }
        }
        return best;
    }

    public static void RunSelfTest(string golemRoot)
    {
        string expected = Path.Combine(golemRoot, "golem_workspace.json");
        if (OperatingSystem.IsWindows())
        {
            string[] cases =
            [
                "/run/media/andy/VAULT/Golem and Kiln/Kiln/golem_workspace.json",
                "/var/mnt/SSD/Golem and Kiln/Kiln/golem_workspace.json",
                @"Z:\Golem and Kiln\Kiln\golem_workspace.json"
            ];
            foreach (string input in cases)
            {
                string? translated = TranslateForCurrentOs(input, golemRoot);
                if (!string.Equals(translated, expected, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"CrossOsPath Windows translation mismatch for '{input}': expected '{expected}', got '{translated}'.");
                }
            }

            string expectedFuture = Path.Combine(golemRoot, "semantic", "FutureGame");
            string? futureTranslated = TranslateForCurrentOs(
                "/run/media/andy/VAULT/Golem and Kiln/Kiln/semantic/FutureGame",
                golemRoot);
            if (!string.Equals(futureTranslated, expectedFuture, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"CrossOsPath future subpath mismatch: expected '{expectedFuture}', got '{futureTranslated}'.");
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            (string? mountRoot, string? winDrive) = ResolveSharedDriveRoots(
                golemRoot,
                [@"R:\Golem and Kiln\Kiln\semantic\TestGame"]);
            if (string.IsNullOrWhiteSpace(mountRoot) || !string.Equals(winDrive, "R:", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"CrossOsPath failed to resolve Linux mount root/drive for '{golemRoot}' (got mount='{mountRoot}', drive='{winDrive}').");
            }
            string? translated = TranslateForCurrentOs(@"R:\Golem and Kiln\Kiln\golem_workspace.json", golemRoot, winDrive, mountRoot);
            if (!string.Equals(translated, expected, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"CrossOsPath translation mismatch: expected '{expected}', got '{translated}'.");
            }
            string? translatedOtherMount = TranslateForCurrentOs("/mnt/other/Golem and Kiln/Kiln/golem_workspace.json", golemRoot, winDrive, mountRoot);
            if (!string.Equals(translatedOtherMount, expected, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"CrossOsPath other-mount mismatch: expected '{expected}', got '{translatedOtherMount}'.");
            }
        }
    }
}

public sealed record PreparedExecutableLaunch(
    string FileName,
    string Arguments,
    string WorkingDirectory,
    Dictionary<string, string>? ExtraEnv = null,
    string? RunnerDescription = null);

/// <summary>
/// Cross-platform desktop shell helpers (file manager, file/URL open, PATH lookup, and Wine/Proton launch prep).
/// </summary>
public static class PlatformShell
{
    public static void OpenFolder(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{dir}\"",
                    UseShellExecute = true
                });
            }
            else if (OperatingSystem.IsMacOS())
            {
                var psi = new ProcessStartInfo { FileName = "open", UseShellExecute = false };
                psi.ArgumentList.Add(dir);
                Process.Start(psi);
            }
            else
            {
                var psi = new ProcessStartInfo { FileName = "xdg-open", UseShellExecute = false };
                psi.ArgumentList.Add(dir);
                Process.Start(psi);
            }
        }
        catch { }
    }

    public static void RevealFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        try
        {
            string full = Path.GetFullPath(filePath);
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{full}\"",
                    UseShellExecute = true
                });
                return;
            }

            if (OperatingSystem.IsMacOS())
            {
                var psi = new ProcessStartInfo { FileName = "open", UseShellExecute = false };
                psi.ArgumentList.Add("-R");
                psi.ArgumentList.Add(full);
                Process.Start(psi);
                return;
            }

            if (File.Exists(full))
            {
                string? dbusSend = FindSystemExecutable("dbus-send");
                if (!string.IsNullOrWhiteSpace(dbusSend))
                {
                    try
                    {
                        string uri = new Uri(full).AbsoluteUri;
                        var psi = new ProcessStartInfo
                        {
                            FileName = dbusSend,
                            UseShellExecute = false,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            CreateNoWindow = true
                        };
                        psi.ArgumentList.Add("--session");
                        psi.ArgumentList.Add("--dest=org.freedesktop.FileManager1");
                        psi.ArgumentList.Add("--type=method_call");
                        psi.ArgumentList.Add("/org/freedesktop/FileManager1");
                        psi.ArgumentList.Add("org.freedesktop.FileManager1.ShowItems");
                        psi.ArgumentList.Add($"array:string:{uri}");
                        psi.ArgumentList.Add("string:");
                        using Process? proc = Process.Start(psi);
                        if (proc is not null && proc.WaitForExit(1500) && proc.ExitCode == 0)
                        {
                            return;
                        }
                    }
                    catch { }
                }
            }

            string? parent = Directory.Exists(full) ? full : Path.GetDirectoryName(full);
            if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
            {
                OpenFolder(parent);
            }
        }
        catch { }
    }

    public static void OpenFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo { FileName = filePath, UseShellExecute = true });
            }
            else if (OperatingSystem.IsMacOS())
            {
                var psi = new ProcessStartInfo { FileName = "open", UseShellExecute = false };
                psi.ArgumentList.Add(filePath);
                Process.Start(psi);
            }
            else
            {
                var psi = new ProcessStartInfo { FileName = "xdg-open", UseShellExecute = false };
                psi.ArgumentList.Add(filePath);
                Process.Start(psi);
            }
        }
        catch { }
    }

    public static void OpenUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            }
            else if (OperatingSystem.IsMacOS())
            {
                var psi = new ProcessStartInfo { FileName = "open", UseShellExecute = false };
                psi.ArgumentList.Add(url);
                Process.Start(psi);
            }
            else
            {
                var psi = new ProcessStartInfo { FileName = "xdg-open", UseShellExecute = false };
                psi.ArgumentList.Add(url);
                Process.Start(psi);
            }
        }
        catch { }
    }

    public static string? FindSystemExecutable(params string[] names)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return null;

        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = dir.Trim().Trim('"');
            if (string.IsNullOrEmpty(trimmed) || !Directory.Exists(trimmed)) continue;
            foreach (string name in names)
            {
                if (OperatingSystem.IsWindows())
                {
                    string exeName = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : name + ".exe";
                    string candExe = Path.Combine(trimmed, exeName);
                    if (File.Exists(candExe)) return candExe;
                    string candBare = Path.Combine(trimmed, name);
                    if (File.Exists(candBare)) return candBare;
                }
                else
                {
                    string candBare = Path.Combine(trimmed, name);
                    if (File.Exists(candBare)) return candBare;
                }
            }
        }
        return null;
    }

    public static PreparedExecutableLaunch PrepareExecutableLaunch(
        string exePath,
        string arguments,
        string workingDirectory,
        string? prefixBaseDir = null)
    {
        string cleanArgs = arguments ?? "";
        string workDir = string.IsNullOrWhiteSpace(workingDirectory)
            ? (Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory)
            : workingDirectory;

        if (!OperatingSystem.IsLinux())
        {
            return new PreparedExecutableLaunch(exePath, cleanArgs, workDir);
        }

        if (exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            string? protonScript = FindBestProtonScript();
            if (!string.IsNullOrWhiteSpace(protonScript))
            {
                string compatData = !string.IsNullOrWhiteSpace(prefixBaseDir)
                    ? prefixBaseDir
                    : Path.Combine(workDir, "userdata", "wine_prefix");
                try { Directory.CreateDirectory(compatData); } catch { }

                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string steamRoot = Path.Combine(home, ".local", "share", "Steam");
                if (!Directory.Exists(steamRoot))
                {
                    steamRoot = Path.Combine(home, ".steam", "root");
                }

                var env = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["STEAM_COMPAT_DATA_PATH"] = compatData,
                    ["STEAM_COMPAT_CLIENT_INSTALL_PATH"] = steamRoot
                };
                string args = string.IsNullOrWhiteSpace(cleanArgs)
                    ? $"waitforexitandrun \"{exePath}\""
                    : $"waitforexitandrun \"{exePath}\" {cleanArgs}";
                return new PreparedExecutableLaunch(
                    protonScript,
                    args,
                    workDir,
                    env,
                    $"Proton ({Path.GetFileName(Path.GetDirectoryName(protonScript))})");
            }

            string? wine = FindSystemExecutable("wine") ?? (File.Exists("/usr/bin/wine") ? "/usr/bin/wine" : null);
            if (!string.IsNullOrWhiteSpace(wine))
            {
                string args = string.IsNullOrWhiteSpace(cleanArgs)
                    ? $"\"{exePath}\""
                    : $"\"{exePath}\" {cleanArgs}";
                return new PreparedExecutableLaunch(wine, args, workDir, null, "Wine");
            }
        }
        else
        {
            TryEnsureExecutableBit(exePath);
        }

        return new PreparedExecutableLaunch(exePath, cleanArgs, workDir);
    }

    public static void TryEnsureExecutableBit(string path)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(path)) return;
        try
        {
            UnixFileMode mode = File.GetUnixFileMode(path);
            if ((mode & UnixFileMode.UserExecute) == 0)
            {
                File.SetUnixFileMode(path, mode | UnixFileMode.UserExecute);
            }
        }
        catch { }
    }

    private static string? FindBestProtonScript()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] searchRoots =
        [
            Path.Combine(home, "Golem", "proton"),
            Path.Combine(home, "GolemPlay", "proton"),
            Path.Combine(home, ".local", "share", "Steam", "compatibilitytools.d"),
            Path.Combine(home, ".steam", "root", "compatibilitytools.d"),
            Path.Combine(home, ".local", "share", "Steam", "steamapps", "common")
        ];

        foreach (string root in searchRoots)
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (string sub in Directory.EnumerateDirectories(root)
                    .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                {
                    string name = Path.GetFileName(sub);
                    if (root.EndsWith("common", StringComparison.OrdinalIgnoreCase)
                        && !name.StartsWith("Proton", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    string protonPath = Path.Combine(sub, "proton");
                    if (File.Exists(protonPath))
                    {
                        return protonPath;
                    }
                }
            }
            catch { }
        }
        return null;
    }
}
