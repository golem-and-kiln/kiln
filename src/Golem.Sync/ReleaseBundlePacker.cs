using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Golem.Sync;

public sealed class PortTargetDiscovery
{
    public string PortDir { get; set; } = "";
    public string? WindowsExePath { get; set; }
    public string? WindowsBinDir { get; set; }
    public string? NativeGameRoot { get; set; }
    public string? LinuxExePath { get; set; }
    public string? LinuxBinDir { get; set; }
    public List<string> ModFolders { get; set; } = [];
    public bool HasAnyBinary => !string.IsNullOrWhiteSpace(WindowsExePath) || !string.IsNullOrWhiteSpace(LinuxExePath);
}

public static class ReleaseBundlePacker
{
    private static readonly string[] ExcludeExeSubstrs =
    [
        "test", "compiler", "tool", "glslang", "bench", "sampler", "replay", "a.exe", "_vanilla"
    ];

    private static readonly HashSet<string> SkippedRuntimeExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdb", ".ilk", ".exp", ".lib", ".a", ".o", ".obj", ".log", ".tmp", ".dmp", ".bak", ".dxvk-cache",
        ".ninja", ".ninja_deps", ".ninja_log", ".cmake", ".c", ".cpp", ".cc", ".cxx", ".h", ".hpp", ".hh"
    };

    private static readonly HashSet<string> SkippedRuntimeDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "userdata", "CMakeFiles", "recomp_unity", "semantic_bridge", "decomp_src", "Testing", "third_party", ".cmake"
    };

    private static readonly HashSet<string> SkippedRuntimeFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "CMakeCache.txt", "compile_commands.json", "CTestTestfile.cmake", "build.ninja", "cmake_install.cmake", "build_rev.h"
    };

    private static readonly HashSet<string> SkippedNativePcDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "editor", "screenshots", "backups", ".git", "_golem_vanilla_backup", "savegames", "save", "saves"
    };

    private static readonly string[] SkippedNativePcRelPrefixes =
    [
        "user data/logs/", "user data/screenshots/", "user data/save/"
    ];

    private static readonly HashSet<string> SkippedNativePcFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "editor.exe", "editor.lua", "error.log", "log.txt", "editor.log", "collectibles.cfg",
        ".gitignore", ".gitattributes"
    };

    private static readonly HashSet<string> AlreadyCompressedExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pak", ".zip", ".7z", ".rar", ".gz", ".xz",
        ".ogg", ".mp3", ".bik", ".webm", ".mp4",
        ".jpg", ".jpeg", ".png", ".dds"
    };

    public static PortTargetDiscovery DiscoverPortTargets(string portDir)
    {
        var result = new PortTargetDiscovery { PortDir = portDir };
        if (string.IsNullOrWhiteSpace(portDir) || !Directory.Exists(portDir))
        {
            return result;
        }

        string outDir = Path.Combine(portDir, "out");
        if (Directory.Exists(outDir))
        {
            // Windows binaries
            var winExes = Directory.EnumerateFiles(outDir, "*.exe", SearchOption.AllDirectories)
                .Where(f =>
                {
                    string low = Path.GetFileName(f).ToLowerInvariant();
                    return !ExcludeExeSubstrs.Any(bad => low.Contains(bad, StringComparison.Ordinal));
                })
                .OrderBy(f => f.Contains("linux", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ThenBy(f => f.Length)
                .ToList();

            if (winExes.Count > 0)
            {
                result.WindowsExePath = winExes[0];
                result.WindowsBinDir = Path.GetDirectoryName(winExes[0]);
            }

            // Linux ELF binaries
            string[] linuxSubDirs =
            [
                Path.Combine(outDir, "linux-x64"),
                Path.Combine(outDir, "linux-clang"),
                Path.Combine(outDir, "linux")
            ];

            var linuxCandidates = new List<string>();
            foreach (string sub in linuxSubDirs)
            {
                if (!Directory.Exists(sub)) continue;
                linuxCandidates.AddRange(Directory.EnumerateFiles(sub, "*", SearchOption.TopDirectoryOnly)
                    .Where(IsRunnableLinuxBinary));
            }

            if (linuxCandidates.Count == 0)
            {
                linuxCandidates.AddRange(Directory.EnumerateFiles(outDir, "*", SearchOption.AllDirectories)
                    .Where(f => !f.EndsWith(".so", StringComparison.OrdinalIgnoreCase)
                        && !Path.GetFileName(f).Contains(".so.", StringComparison.OrdinalIgnoreCase)
                        && IsRunnableLinuxBinary(f)));
            }

            if (linuxCandidates.Count > 0)
            {
                result.LinuxExePath = linuxCandidates[0];
                result.LinuxBinDir = Path.GetDirectoryName(linuxCandidates[0]);
            }
        }

        string modsDir = Path.Combine(portDir, "mods");
        if (Directory.Exists(modsDir))
        {
            result.ModFolders = Directory.EnumerateDirectories(modsDir)
                .Select(Path.GetFileName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .Cast<string>()
                .ToList();
        }

        return result;
    }

    public static async Task<(string ZipPath, ReleaseManifest Manifest)> PackRcBundleAsync(
        string gameTitle,
        string platform,
        string? portDir,
        string? romPath,
        string version,
        string sourceDevice,
        string destZipPath,
        bool includeMods = true,
        GameMetadataPayload? metadata = null,
        string? coverImagePath = null,
        string? heroImagePath = null,
        string? nativeExePath = null,
        string? portVersion = null,
        string? versionNotes = null,
        CancellationToken ct = default,
        string? nativeGameRoot = null,
        IProgress<TransferProgress>? packProgress = null,
        ReleaseFileIndex? baseFileIndex = null)
    {
        PortTargetDiscovery targets = !string.IsNullOrWhiteSpace(portDir)
            ? DiscoverPortTargets(portDir)
            : new PortTargetDiscovery();

        string? effectiveWinRoot = null;
        if (!targets.HasAnyBinary && !string.IsNullOrWhiteSpace(nativeExePath) && File.Exists(nativeExePath))
        {
            targets.WindowsExePath = nativeExePath;
            targets.WindowsBinDir = Path.GetDirectoryName(nativeExePath);
            if (!string.IsNullOrWhiteSpace(nativeGameRoot) && Directory.Exists(nativeGameRoot))
            {
                string rootFull = Path.GetFullPath(nativeGameRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string rootPrefix = rootFull + Path.DirectorySeparatorChar;
                string exeFull = Path.GetFullPath(nativeExePath);
                if (exeFull.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    effectiveWinRoot = rootFull;
                    targets.NativeGameRoot = effectiveWinRoot;
                }
            }
        }
        else
        {
            effectiveWinRoot = ResolveEffectiveWinRoot(targets);
        }

        if (!targets.HasAnyBinary)
        {
            throw new InvalidOperationException($"No runnable Windows or Linux build found for '{gameTitle}'.");
        }

        string gameId = SyncPathHelper.SlugifyGameId(gameTitle);
        PortVersionInfo? diskVer = !string.IsNullOrWhiteSpace(portDir)
            ? PortVersionService.EnsureAutoVersioned(portDir, targets)
            : null;
        string normalizedPortVer = !string.IsNullOrWhiteSpace(portVersion)
            ? PortVersionService.Normalize(portVersion)
            : (diskVer?.Version ?? PortVersionService.DefaultVersion);
        string? effectiveNotes = !string.IsNullOrWhiteSpace(versionNotes) ? versionNotes : diskVer?.Notes;

        string rawDisplayVer = string.IsNullOrWhiteSpace(version)
            ? PortVersionService.FormatDisplay(normalizedPortVer)
            : version;
        string safeVersion = SyncPathHelper.SanitizeSegment(rawDisplayVer);
        string binaryHash = PortVersionService.ComputeBinaryFingerprint(targets);

        string? romFileName = null;
        string? romSha = null;
        long romSize = 0;
        bool isNativePc = string.Equals(platform, "pc", StringComparison.OrdinalIgnoreCase);
        if (!isNativePc && !string.IsNullOrWhiteSpace(romPath) && File.Exists(romPath))
        {
            romFileName = Path.GetFileName(romPath);
            romSize = new FileInfo(romPath).Length;
            romSha = await SyncPathHelper.ComputeSha256Async(romPath, ct).ConfigureAwait(false);
        }

        string platLower = (platform ?? "").Trim().ToLowerInvariant();
        string romArgFlag = platLower == "ps2" ? "--disc" : "--rom";
        string? memcardArgFlag = platLower == "ps2" ? "--memcard" : null;

        List<ControlBindingEntry>? defaultControls = null;
        if (!string.IsNullOrWhiteSpace(portDir))
        {
            string canonicalControlsPath = Path.Combine(portDir, "userdata", "default_controls.json");
            GameControlsConfig? canonical = PortControlsTranslator.LoadDefaultControlsFile(canonicalControlsPath, gameTitle, platLower);
            if (canonical is { Bindings.Count: > 0 })
            {
                defaultControls = canonical.Bindings;
            }
            else
            {
                string portSettingsPath = Path.Combine(portDir, "userdata", "settings.json");
                defaultControls = PortControlsTranslator.LoadFromSettingsJson(portSettingsPath, gameTitle, platLower).Bindings;
            }
        }

        var manifest = new ReleaseManifest
        {
            GameId = gameId,
            GameTitle = gameTitle,
            Platform = platLower,
            Version = safeVersion,
            PortVersion = normalizedPortVer,
            VersionNotes = string.IsNullOrWhiteSpace(effectiveNotes) ? null : effectiveNotes,
            BinaryHash = binaryHash,
            CreatedAtUtc = DateTime.UtcNow.ToString("O"),
            SourceDevice = sourceDevice,
            RomFileName = romFileName,
            RomSha256 = romSha,
            RomSizeBytes = romSize,
            RomArgFlag = romArgFlag,
            MemcardArgFlag = memcardArgFlag,
            ModFolders = includeMods ? targets.ModFolders : [],
            DefaultControls = defaultControls,
            Metadata = metadata
        };

        string? parentDir = Path.GetDirectoryName(destZipPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }
        if (File.Exists(destZipPath))
        {
            File.Delete(destZipPath);
        }

        List<PackEntry> allEntries;
        long allBytes;
        (allEntries, allBytes) = CollectPackEntries(
            targets,
            portDir,
            effectiveWinRoot,
            includeMods,
            coverImagePath,
            heroImagePath,
            isNativePc,
            gameTitle,
            platLower);

        if (!string.IsNullOrWhiteSpace(targets.LinuxExePath) && !string.IsNullOrWhiteSpace(targets.LinuxBinDir))
        {
            manifest.LinuxRelativeExe = $"linux-x64/{Path.GetFileName(targets.LinuxExePath)}";
        }
        if (!string.IsNullOrWhiteSpace(targets.WindowsExePath) && !string.IsNullOrWhiteSpace(targets.WindowsBinDir))
        {
            if (!string.IsNullOrWhiteSpace(effectiveWinRoot))
            {
                string relExe = SyncPathHelper.NormalizeForwardSlashes(Path.GetRelativePath(effectiveWinRoot, targets.WindowsExePath));
                manifest.WindowsRelativeExe = $"win-x64/{relExe}";
            }
            else
            {
                manifest.WindowsRelativeExe = $"win-x64/{Path.GetFileName(targets.WindowsExePath)}";
            }
        }

        ReleaseFileIndex targetIndex = await BuildFileIndexAsync(
            allEntries,
            gameId,
            safeVersion,
            normalizedPortVer,
            ct).ConfigureAwait(false);

        manifest.TotalFileCount = allEntries.Count;

        List<PackEntry> entriesToPack = allEntries;
        long totalPackBytes = allBytes;

        if (baseFileIndex is { Files.Count: > 0 } && !string.IsNullOrWhiteSpace(baseFileIndex.Version))
        {
            (List<PackEntry> changedEntries, long changedBytes, List<string> deletedFiles) =
                ComputeDeltaEntries(allEntries, targetIndex, baseFileIndex);
            entriesToPack = changedEntries;
            totalPackBytes = changedBytes;
            manifest.IsDelta = true;
            manifest.BaseVersion = SyncPathHelper.SanitizeSegment(baseFileIndex.Version);
            manifest.DeletedFiles = deletedFiles;
            manifest.ChangedFileCount = changedEntries.Count;
        }
        else
        {
            manifest.IsDelta = false;
            manifest.ChangedFileCount = allEntries.Count;
        }

        long packedBytes = 0;
        int lastReportBucket = -1;
        long lastReportTicks = 0;
        long safeTotalPackBytes = Math.Max(1L, totalPackBytes);

        using var zip = ZipFile.Open(destZipPath, ZipArchiveMode.Create);

        packProgress?.Report(new TransferProgress
        {
            Operation = "Packing",
            FileName = gameTitle,
            BytesTransferred = 0,
            TotalBytes = totalPackBytes
        });

        byte[] copyBuf = new byte[256 * 1024];
        foreach (PackEntry packEntry in entriesToPack)
        {
            ct.ThrowIfCancellationRequested();
            await WriteEntryAsync(zip, packEntry, copyBuf, deltaBytes =>
            {
                packedBytes += deltaBytes;
                if (packProgress is null) return;
                int bucket = (int)(Math.Clamp(packedBytes * 100.0 / safeTotalPackBytes, 0.0, 100.0) * 2.0); // 0.5% steps
                long nowTicks = Environment.TickCount64;
                if (bucket != lastReportBucket && (nowTicks - lastReportTicks >= 150 || packedBytes >= totalPackBytes))
                {
                    lastReportBucket = bucket;
                    lastReportTicks = nowTicks;
                    packProgress.Report(new TransferProgress
                    {
                        Operation = "Packing",
                        FileName = packEntry.EntryPath,
                        BytesTransferred = Math.Min(packedBytes, totalPackBytes),
                        TotalBytes = totalPackBytes
                    });
                }
            }, ct).ConfigureAwait(false);
        }

        packProgress?.Report(new TransferProgress
        {
            Operation = "Packing",
            FileName = gameTitle,
            BytesTransferred = totalPackBytes,
            TotalBytes = totalPackBytes
        });

        ZipArchiveEntry fileIndexEntry = zip.CreateEntry(HandheldStorageManager.FileIndexFileName, CompressionLevel.Fastest);
        await using (Stream fis = fileIndexEntry.Open())
        {
            await JsonSerializer.SerializeAsync(fis, targetIndex, GolemSyncDefaults.CompactJsonOptions, ct).ConfigureAwait(false);
        }

        // Also copy any runtime data folders required by the port (like data/ if small & non-retail) only if explicitly beside exe
        ZipArchiveEntry manifestEntry = zip.CreateEntry("manifest.json", CompressionLevel.Fastest);
        await using (Stream ms = manifestEntry.Open())
        {
            await JsonSerializer.SerializeAsync(ms, manifest, GolemSyncDefaults.JsonOptions, ct).ConfigureAwait(false);
        }

        return (destZipPath, manifest);
    }

    public static string BuildDropRomHereReadme(string gameTitle, string platform, string exeFileName)
    {
        string cleanTitle = string.IsNullOrWhiteSpace(gameTitle) ? "this game" : gameTitle.Trim();
        string cleanExe = string.IsNullOrWhiteSpace(exeFileName) ? "the port executable" : exeFileName.Trim();
        string platNorm = (platform ?? "").Trim().ToLowerInvariant();
        (string platformDisplay, string exts) = platNorm switch
        {
            "n64" => ("Nintendo 64", ".z64, .v64, or .n64"),
            "ps2" => ("PlayStation 2", ".chd or .iso, or extracted disc folder"),
            "ps1" => ("PlayStation", ".bin/.cue or .chd"),
            _ => (string.IsNullOrWhiteSpace(platform) ? "CONSOLE" : platform.Trim().ToUpperInvariant(), "retail ROM/ISO")
        };

        return $"""
====================================================================
  DROP ROM HERE (Standalone PC Port Users Only)
====================================================================

This folder is ONLY for users who are running this PC port standalone
without Golem.

If you are using Golem:
  You do NOT need to put anything in this folder. Golem's global ROMs
  folder (Settings -> General -> Open ROMs Folder) is just as good as
  this folder and automatically handles ROM matching, updates, and saves.

If you are NOT using Golem (Standalone Usage):
  Drop your own lawfully dumped retail {cleanTitle} ({platformDisplay}) file
  ({exts}) directly into this "drop rom here" folder, then launch
  {cleanExe}.

The port will automatically find your retail image inside this folder
(regardless of filename) and read it strictly read-only without
modifying your original file.
====================================================================
""".Replace("\r\n", "\n") + "\n";
    }

    public static (long TotalBytes, int FileCount) EstimateBundleBytes(
        PortTargetDiscovery targets,
        string? portDir = null,
        bool includeMods = true,
        string? coverImagePath = null,
        string? heroImagePath = null,
        string? gameTitle = null,
        string? platform = null)
    {
        if (targets is null || !targets.HasAnyBinary) return (0, 0);
        string? effectiveWinRoot = ResolveEffectiveWinRoot(targets);
        bool isNativePc = string.Equals(platform, "pc", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(effectiveWinRoot);
        (List<PackEntry> entries, long totalBytes) =
            CollectPackEntries(targets, portDir, effectiveWinRoot, includeMods, coverImagePath, heroImagePath, isNativePc, gameTitle, platform);
        return (totalBytes, entries.Count);
    }

    public static async Task<(long BytesToPack, int FilesToPack, int TotalFiles, int DeletedFiles, bool IsDelta)> EstimateDeltaBundleAsync(
        PortTargetDiscovery targets,
        string? portDir = null,
        bool includeMods = true,
        string? coverImagePath = null,
        string? heroImagePath = null,
        ReleaseFileIndex? baseFileIndex = null,
        CancellationToken ct = default,
        string? gameTitle = null,
        string? platform = null)
    {
        if (targets is null || !targets.HasAnyBinary) return (0, 0, 0, 0, false);
        string? effectiveWinRoot = ResolveEffectiveWinRoot(targets);
        bool isNativePc = string.Equals(platform, "pc", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(effectiveWinRoot);
        (List<PackEntry> entries, long totalBytes) =
            CollectPackEntries(targets, portDir, effectiveWinRoot, includeMods, coverImagePath, heroImagePath, isNativePc, gameTitle, platform);

        if (baseFileIndex is null || baseFileIndex.Files.Count == 0 || string.IsNullOrWhiteSpace(baseFileIndex.Version))
        {
            return (totalBytes, entries.Count, entries.Count, 0, false);
        }

        ReleaseFileIndex targetIndex = await BuildFileIndexAsync(
            entries,
            baseFileIndex.GameId,
            baseFileIndex.Version,
            baseFileIndex.PortVersion,
            ct).ConfigureAwait(false);

        (List<PackEntry> changedEntries, long changedBytes, List<string> deletedFiles) =
            ComputeDeltaEntries(entries, targetIndex, baseFileIndex);

        return (changedBytes, changedEntries.Count, entries.Count, deletedFiles.Count, true);
    }

    private static string? ResolveEffectiveWinRoot(PortTargetDiscovery targets)
    {
        if (string.IsNullOrWhiteSpace(targets.NativeGameRoot) || !Directory.Exists(targets.NativeGameRoot))
        {
            return null;
        }
        return Path.GetFullPath(targets.NativeGameRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private sealed class CachedFileHash
    {
        public long SizeBytes { get; set; }
        public long LastWriteTicks { get; set; }
        public string Sha256 { get; set; } = "";
    }

    private static readonly object ShaCacheLock = new();
    private static readonly string ShaCachePath = Path.Combine(Path.GetTempPath(), "golem_sha256_cache.json");
    private static ConcurrentDictionary<string, CachedFileHash>? _shaCache;

    private static ConcurrentDictionary<string, CachedFileHash> EnsureShaCacheLoaded()
    {
        if (_shaCache is not null) return _shaCache;
        lock (ShaCacheLock)
        {
            if (_shaCache is not null) return _shaCache;
            StringComparer comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var dict = new ConcurrentDictionary<string, CachedFileHash>(comparer);
            try
            {
                if (File.Exists(ShaCachePath))
                {
                    string json = File.ReadAllText(ShaCachePath);
                    var loaded = JsonSerializer.Deserialize<Dictionary<string, CachedFileHash>>(json, GolemSyncDefaults.CompactJsonOptions);
                    if (loaded is not null)
                    {
                        foreach (var kv in loaded)
                        {
                            if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value is not null && !string.IsNullOrWhiteSpace(kv.Value.Sha256))
                            {
                                dict[kv.Key] = kv.Value;
                            }
                        }
                    }
                }
            }
            catch
            {
            }
            _shaCache = dict;
            return _shaCache;
        }
    }

    private static void SaveShaCache(ConcurrentDictionary<string, CachedFileHash> cache)
    {
        lock (ShaCacheLock)
        {
            try
            {
                var snapshot = new Dictionary<string, CachedFileHash>(cache, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                string tmp = $"{ShaCachePath}.{Guid.NewGuid():N}.tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot, GolemSyncDefaults.CompactJsonOptions));
                File.Move(tmp, ShaCachePath, overwrite: true);
            }
            catch
            {
            }
        }
    }

    private readonly record struct PackEntry(string? SourcePath, string EntryPath, long SizeBytes, byte[]? SyntheticBytes = null);

    private static async Task<ReleaseFileIndex> BuildFileIndexAsync(
        List<PackEntry> entries,
        string gameId,
        string version,
        string? portVersion,
        CancellationToken ct)
    {
        ConcurrentDictionary<string, CachedFileHash> cache = EnsureShaCacheLoaded();
        var resolvedHashes = new string[entries.Count];
        var toHash = new List<(int Index, string FullPath, long SizeBytes, long LastWriteTicks)>();

        for (int i = 0; i < entries.Count; i++)
        {
            PackEntry entry = entries[i];
            if (entry.SyntheticBytes is { } syntheticBytes)
            {
                resolvedHashes[i] = Convert.ToHexString(SHA256.HashData(syntheticBytes)).ToLowerInvariant();
                continue;
            }

            string fullPath = Path.GetFullPath(entry.SourcePath!);
            long writeTicks = File.GetLastWriteTimeUtc(fullPath).Ticks;
            if (cache.TryGetValue(fullPath, out CachedFileHash? cached)
                && cached.SizeBytes == entry.SizeBytes
                && cached.LastWriteTicks == writeTicks
                && !string.IsNullOrWhiteSpace(cached.Sha256))
            {
                resolvedHashes[i] = cached.Sha256;
            }
            else
            {
                toHash.Add((i, fullPath, entry.SizeBytes, writeTicks));
            }
        }

        if (toHash.Count > 0)
        {
            int workers = Math.Clamp(Environment.ProcessorCount, 2, 8);
            await Parallel.ForEachAsync(
                toHash,
                new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = ct },
                async (item, itemCt) =>
                {
                    string sha = await SyncPathHelper.ComputeSha256Async(item.FullPath, itemCt).ConfigureAwait(false);
                    resolvedHashes[item.Index] = sha;
                    cache[item.FullPath] = new CachedFileHash
                    {
                        SizeBytes = item.SizeBytes,
                        LastWriteTicks = item.LastWriteTicks,
                        Sha256 = sha
                    };
                }).ConfigureAwait(false);

            SaveShaCache(cache);
        }

        var files = new List<ReleaseFileEntry>(entries.Count);
        for (int i = 0; i < entries.Count; i++)
        {
            files.Add(new ReleaseFileEntry
            {
                Path = SyncPathHelper.NormalizeForwardSlashes(entries[i].EntryPath),
                SizeBytes = entries[i].SizeBytes,
                Sha256 = resolvedHashes[i]
            });
        }
        files.Sort((a, b) => StringComparer.Ordinal.Compare(a.Path, b.Path));

        return new ReleaseFileIndex
        {
            GameId = gameId,
            Version = version,
            PortVersion = portVersion,
            GeneratedAtUtc = DateTime.UtcNow.ToString("O"),
            Files = files
        };
    }

    private static (List<PackEntry> ChangedEntries, long ChangedBytes, List<string> DeletedFiles)
        ComputeDeltaEntries(
            List<PackEntry> allEntries,
            ReleaseFileIndex targetIndex,
            ReleaseFileIndex baseFileIndex)
    {
        var baseMap = new Dictionary<string, ReleaseFileEntry>(StringComparer.Ordinal);
        foreach (ReleaseFileEntry entry in baseFileIndex.Files)
        {
            string norm = SyncPathHelper.NormalizeForwardSlashes(entry.Path);
            if (!string.IsNullOrWhiteSpace(norm))
            {
                baseMap[norm] = entry;
            }
        }

        var targetHashMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (ReleaseFileEntry entry in targetIndex.Files)
        {
            targetHashMap[entry.Path] = entry.Sha256;
        }

        var changed = new List<PackEntry>();
        long changedBytes = 0;

        foreach (PackEntry packEntry in allEntries)
        {
            string norm = SyncPathHelper.NormalizeForwardSlashes(packEntry.EntryPath);
            if (baseMap.TryGetValue(norm, out ReleaseFileEntry? prev)
                && prev.SizeBytes == packEntry.SizeBytes
                && targetHashMap.TryGetValue(norm, out string? targetSha)
                && string.Equals(prev.Sha256, targetSha, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            changed.Add(packEntry);
            changedBytes += packEntry.SizeBytes;
        }

        var deleted = new List<string>();
        foreach (string basePath in baseMap.Keys)
        {
            if (!targetHashMap.ContainsKey(basePath))
            {
                deleted.Add(basePath);
            }
        }
        deleted.Sort(StringComparer.Ordinal);

        return (changed, changedBytes, deleted);
    }

    private static (List<PackEntry> Entries, long TotalBytes) CollectPackEntries(
        PortTargetDiscovery targets,
        string? portDir,
        string? effectiveWinRoot,
        bool includeMods,
        string? coverImagePath,
        string? heroImagePath,
        bool isNativePc = false,
        string? gameTitle = null,
        string? platform = null)
    {
        var entries = new List<PackEntry>();
        long totalBytes = 0;

        void AddEntry(string filePath, string entryPath)
        {
            var fi = new FileInfo(filePath);
            entries.Add(new PackEntry(filePath, entryPath, fi.Length));
            totalBytes += fi.Length;
        }

        void AddSyntheticEntry(string entryPath, byte[] bytes)
        {
            entries.Add(new PackEntry(null, entryPath, bytes.Length, bytes));
            totalBytes += bytes.Length;
        }

        if (!string.IsNullOrWhiteSpace(targets.LinuxExePath) && !string.IsNullOrWhiteSpace(targets.LinuxBinDir) && Directory.Exists(targets.LinuxBinDir))
        {
            foreach (string file in Directory.EnumerateFiles(targets.LinuxBinDir, "*", SearchOption.AllDirectories))
            {
                string rel = SyncPathHelper.NormalizeForwardSlashes(Path.GetRelativePath(targets.LinuxBinDir, file));
                string fileName = Path.GetFileName(file);
                string ext = Path.GetExtension(file);
                if (ShouldSkipRuntimeFile(rel, fileName, ext, isNativePcRoot: false)) continue;
                AddEntry(file, $"linux-x64/{rel}");
            }
        }

        if (!string.IsNullOrWhiteSpace(targets.WindowsExePath) && !string.IsNullOrWhiteSpace(targets.WindowsBinDir))
        {
            bool isNativeRoot = !string.IsNullOrWhiteSpace(effectiveWinRoot);
            string winDir = isNativeRoot ? effectiveWinRoot! : targets.WindowsBinDir;
            if (Directory.Exists(winDir))
            {
                foreach (string file in Directory.EnumerateFiles(winDir, "*", SearchOption.AllDirectories))
                {
                    string rel = SyncPathHelper.NormalizeForwardSlashes(Path.GetRelativePath(winDir, file));
                    string fileName = Path.GetFileName(file);
                    string ext = Path.GetExtension(file);
                    if (ShouldSkipRuntimeFile(rel, fileName, ext, isNativeRoot)) continue;
                    AddEntry(file, $"win-x64/{rel}");
                }
            }
        }

        if (!isNativePc)
        {
            string effectiveTitle = string.IsNullOrWhiteSpace(gameTitle)
                ? (!string.IsNullOrWhiteSpace(portDir) ? Path.GetFileName(portDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) : "this game")
                : gameTitle;
            string effectivePlatform = platform ?? "";

            if (!string.IsNullOrWhiteSpace(targets.WindowsExePath)
                && !entries.Any(e => string.Equals(e.EntryPath, "win-x64/drop rom here/README.txt", StringComparison.OrdinalIgnoreCase)))
            {
                string readme = BuildDropRomHereReadme(effectiveTitle, effectivePlatform, Path.GetFileName(targets.WindowsExePath));
                AddSyntheticEntry("win-x64/drop rom here/README.txt", Encoding.UTF8.GetBytes(readme));
            }

            if (!string.IsNullOrWhiteSpace(targets.LinuxExePath)
                && !entries.Any(e => string.Equals(e.EntryPath, "linux-x64/drop rom here/README.txt", StringComparison.OrdinalIgnoreCase)))
            {
                string readme = BuildDropRomHereReadme(effectiveTitle, effectivePlatform, Path.GetFileName(targets.LinuxExePath));
                AddSyntheticEntry("linux-x64/drop rom here/README.txt", Encoding.UTF8.GetBytes(readme));
            }
        }

        if (includeMods && targets.ModFolders.Count > 0 && !string.IsNullOrWhiteSpace(portDir))
        {
            string modsRoot = Path.Combine(portDir, "mods");
            if (Directory.Exists(modsRoot))
            {
                foreach (string file in Directory.EnumerateFiles(modsRoot, "*", SearchOption.AllDirectories))
                {
                    if (SyncPathHelper.IsRetailMediaFile(file)) continue;
                    string rel = SyncPathHelper.NormalizeForwardSlashes(Path.GetRelativePath(modsRoot, file));
                    AddEntry(file, $"mods/{rel}");
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(coverImagePath) && File.Exists(coverImagePath))
        {
            string ext = Path.GetExtension(coverImagePath).ToLowerInvariant();
            AddEntry(coverImagePath, $"artwork/cover{ext}");
        }

        if (!string.IsNullOrWhiteSpace(heroImagePath) && File.Exists(heroImagePath))
        {
            string ext = Path.GetExtension(heroImagePath).ToLowerInvariant();
            AddEntry(heroImagePath, $"artwork/hero{ext}");
        }

        return (entries, totalBytes);
    }

    private static bool IsRunnableLinuxBinary(string path)
    {
        string name = Path.GetFileName(path).ToLowerInvariant();
        if (ExcludeExeSubstrs.Any(bad => name.Contains(bad, StringComparison.Ordinal))) return false;
        if (name.EndsWith(".exe", StringComparison.Ordinal) || name.EndsWith(".dll", StringComparison.Ordinal)) return false;
        return SyncPathHelper.IsElfBinary(path);
    }

    internal static bool ShouldSkipRuntimeFile(string relForwardSlash, string fileName, string ext, bool isNativePcRoot)
    {
        string[] segments = relForwardSlash.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length > 1 && segments[..^1].Any(seg => SkippedRuntimeDirs.Contains(seg))) return true;
        if (isNativePcRoot)
        {
            if (segments.Length > 1 && segments[..^1].Any(seg => SkippedNativePcDirs.Contains(seg))) return true;
            if (SkippedNativePcRelPrefixes.Any(prefix => relForwardSlash.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) return true;
        }
        if (!string.IsNullOrEmpty(ext) && SyncPathHelper.IsRetailMediaFile(fileName)) return true;

        if (SkippedRuntimeFiles.Contains(fileName)) return true;
        if (isNativePcRoot && SkippedNativePcFiles.Contains(fileName)) return true;
        if (SkippedRuntimeExts.Contains(ext)) return true;

        string lowName = fileName.ToLowerInvariant();
        if ((ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(ext))
            && ExcludeExeSubstrs.Any(bad => lowName.Contains(bad, StringComparison.Ordinal)))
        {
            return true;
        }
        return false;
    }

    private static async Task WriteEntryAsync(
        ZipArchive zip,
        PackEntry packEntry,
        byte[] buffer,
        Action<int>? onChunkWritten,
        CancellationToken ct)
    {
        if (packEntry.SyntheticBytes is { } syntheticBytes)
        {
            ZipArchiveEntry syntheticEntry = zip.CreateEntry(packEntry.EntryPath, CompressionLevel.Fastest);
            syntheticEntry.LastWriteTime = DateTimeOffset.UtcNow;
            await using Stream es = syntheticEntry.Open();
            await es.WriteAsync(syntheticBytes, ct).ConfigureAwait(false);
            onChunkWritten?.Invoke(syntheticBytes.Length);
            return;
        }

        string filePath = packEntry.SourcePath!;
        var fi = new FileInfo(filePath);
        string ext = Path.GetExtension(filePath);
        CompressionLevel level = AlreadyCompressedExts.Contains(ext)
            ? CompressionLevel.NoCompression
            : CompressionLevel.Fastest;
        ZipArchiveEntry entry = zip.CreateEntry(packEntry.EntryPath, level);
        entry.LastWriteTime = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero);
        await using Stream esFile = entry.Open();
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, buffer.Length, useAsync: true);
        int read;
        while ((read = await fs.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
        {
            await esFile.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            onChunkWritten?.Invoke(read);
        }
    }
}
