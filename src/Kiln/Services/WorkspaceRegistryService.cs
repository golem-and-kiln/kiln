using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DecompObserver.Models;
using DecompObserver.Platforms;
using Golem.Sync;

namespace DecompObserver.Services;

public sealed class WorkspaceRegistryService
{
    public const string ConfigFileName = "golem_workspace.json";
    public const string ContextFileName = "golem_context.json";
    public const string ManifestFileName = "golem.project.json";
    public const string DefaultSourceOrganizationNote =
        "Pre-sort lifted C99 files into human-readable subsystem folders and descriptive filenames under src/game/<subsystem>/<topic>.c (e.g. boot/, core/, render/, camera/, field/, player/, combat/, ai/, menu/, equip/, audio/, util/) with matching headers under include/<subsystem>/. NEVER name files by hex address band or lifting wave (*_band_XX_wY.c, *_w1.c) and NEVER leak wave/batch IDs (*_w10_*) into helper, struct, or global names. Put shared structs in include/types/ instead of duplicating per file, start each .c file with a 1-2 line plain-English comment, and never include foreign game template files (e.g. include/kf4/, kf4_*) or splat shims.";

    public const string DefaultPcPortStandardsNote =
        "Immediately after the vanilla 30-second smoke test passes on any console PC port (N64, PS1, PS2), implement and live-verify EVERY blueprint in blueprints/ tagged genre: Prerequisite whose platforms matches 'all' or the target platform (including Mouse Menus per blueprints/universal-menu-mouse-ux.md on all ports, Golem Overlay per blueprints/golem-f1-overlay.md on console ports, and Controller Pak & Rumble Combo Pak per blueprints/n64-controller-rumble-pak.md on all N64 ports). PC-only Prerequisites (e.g. 100% Portable PC Game per blueprints/pc-full-portability.md) are triggered manually because native PC games skip the console PC port pipeline.";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly object _syncPinLock = new();

    private static readonly HashSet<string> SkipScanDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".idea", "node_modules", "bin", "obj", "out", "build", "toolchain", "__pycache__", "Golem"
    };

    private static readonly HashSet<string> N64RomExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".z64", ".v64", ".n64"
    };

    private static readonly HashSet<string> DiscExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".iso", ".chd", ".bin", ".cue", ".img", ".mdf", ".mds"
    };

    private static readonly HashSet<string> StrictRomScanExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".z64", ".v64", ".n64", ".iso", ".chd", ".cue", ".bin", ".img", ".mdf",
        ".cso", ".wua", ".wux", ".wud", ".vpk", ".pbp"
    };

    private static readonly Regex MultiDiscFileRegex = new(
        @"^(?<base>.+?)\s*\(Disc\s*(?<num>\d+)\)(?<rest>.*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> SkipRomScanDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".idea", "node_modules", "bin", "obj", "out", "build", "toolchain",
        "__pycache__", "Golem", "decomp", "decompiled", "recomp", "port", "native_port",
        "semantic", "pc port", "releases", "userdata"
    };

    private static readonly Regex CueFileDirectiveRegex = new(
        @"^\s*FILE\s+(?:""([^""]+)""|(\S+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public string GolemRoot { get; }
    public string RomsRoot => Path.Combine(GolemRoot, "roms");
    public string SemanticRoot => Path.Combine(GolemRoot, "semantic");
    public string PcPortRoot => Path.Combine(GolemRoot, "pc port");
    public string ReferenceLibraryRoot => Path.Combine(GolemRoot, "reference_library");
    public string BlueprintsRoot => Path.Combine(GolemRoot, "blueprints");
    public string VaultRoot => Path.Combine(GolemRoot, "vault");
    public string ForAgentsPath => Path.Combine(GolemRoot, "FOR_AGENTS.md");
    public string ConfigFilePath => Path.Combine(GolemRoot, ConfigFileName);
    public string ContextFilePath => Path.Combine(GolemRoot, ContextFileName);
    public string ReferenceCachePath => Path.Combine(GolemRoot, "userdata", $"golem_reference_cache.{CrossOsPath.OsTag}.json");
    public string ProjectCachePath => Path.Combine(GolemRoot, "userdata", $"golem_project_cache.{CrossOsPath.OsTag}.json");
    public string MediaRoot => Path.Combine(GolemRoot, "userdata", "media");
    public string GameMetadataFilePath => Path.Combine(GolemRoot, "userdata", "game_metadata.json");

    private sealed class ReferenceScanCacheEntry
    {
        public string Path { get; set; } = "";
        public long RootWriteUtcTicks { get; set; }
        public int TopEntryCount { get; set; }
        public string? LabelOverride { get; set; }
        public string? CategoryHint { get; set; }
        public string? PlatformOverride { get; set; }
        public bool IsLinkedExternal { get; set; }
        public ReferenceLibraryEntry Entry { get; set; } = new();
    }

    private readonly object _configCacheLock = new();
    private GolemWorkspaceConfig? _cachedReadOnlyConfig;
    private long _cachedConfigWriteTicks;
    private long _cachedConfigLength = -1;

    private const int CurrentProjectCacheVersion = 5;

    private sealed class ProjectScanCacheEntry
    {
        public int CacheVersion { get; set; } = CurrentProjectCacheVersion;
        public string Key { get; set; } = "";
        public string Fingerprint { get; set; } = "";
        public GameCanvasSnapshot Snapshot { get; set; } = new();
    }

    private readonly object _referenceCacheLock = new();
    private Dictionary<string, ReferenceScanCacheEntry>? _referenceScanCache;
    private readonly object _projectCacheLock = new();
    private Dictionary<string, ProjectScanCacheEntry>? _projectScanCache;
    private static readonly JsonSerializerOptions CompactJsonOptions = new() { WriteIndented = false };

    public string GetRomsConsoleDir(string platformId)
    {
        string norm = NormalizePlatformId(platformId) ?? PlatformIds.Ps2;
        if (norm is not (PlatformIds.N64 or PlatformIds.Ps1 or PlatformIds.Ps2
            or PlatformIds.Saturn or PlatformIds.Psp or PlatformIds.PsVita or PlatformIds.WiiU))
        {
            norm = PlatformIds.Ps2;
        }
        if (norm == PlatformIds.PsVita)
        {
            string spacedDir = Path.Combine(RomsRoot, "ps vita");
            if (Directory.Exists(spacedDir))
            {
                return spacedDir;
            }
        }
        return Path.Combine(RomsRoot, norm);
    }

    public void EnsureWorkingEnvironmentDirs()
    {
        Directory.CreateDirectory(Path.Combine(RomsRoot, PlatformIds.N64));
        Directory.CreateDirectory(Path.Combine(RomsRoot, PlatformIds.Ps1));
        Directory.CreateDirectory(Path.Combine(RomsRoot, PlatformIds.Ps2));
        Directory.CreateDirectory(SemanticRoot);
        Directory.CreateDirectory(PcPortRoot);
        Directory.CreateDirectory(BlueprintsRoot);
        Directory.CreateDirectory(ReferenceLibraryRoot);
        Directory.CreateDirectory(MediaRoot);
    }

    public WorkspaceRegistryService(string? golemRootOverride = null)
    {
        GolemRoot = string.IsNullOrWhiteSpace(golemRootOverride)
            ? ToolchainManagerService.ResolveGolemRoot()
            : Path.GetFullPath(golemRootOverride);
    }

    public GolemWorkspaceConfig LoadConfig()
    {
        if (!File.Exists(ConfigFilePath))
        {
            return new GolemWorkspaceConfig();
        }
        try
        {
            GolemWorkspaceConfig cfg = JsonSerializer.Deserialize<GolemWorkspaceConfig>(File.ReadAllText(ConfigFilePath))
                ?? new GolemWorkspaceConfig();
            CrossOsPath.TranslateWorkspaceConfig(cfg, GolemRoot);
            return cfg;
        }
        catch
        {
            return new GolemWorkspaceConfig();
        }
    }

    public GolemWorkspaceConfig LoadConfigReadOnly()
    {
        lock (_configCacheLock)
        {
            if (!File.Exists(ConfigFilePath))
            {
                _cachedReadOnlyConfig = null;
                _cachedConfigWriteTicks = 0;
                _cachedConfigLength = -1;
                return new GolemWorkspaceConfig();
            }

            try
            {
                var fi = new FileInfo(ConfigFilePath);
                long ticks = fi.LastWriteTimeUtc.Ticks;
                long len = fi.Length;
                if (_cachedReadOnlyConfig is not null
                    && ticks == _cachedConfigWriteTicks
                    && len == _cachedConfigLength)
                {
                    return _cachedReadOnlyConfig;
                }

                GolemWorkspaceConfig loaded = JsonSerializer.Deserialize<GolemWorkspaceConfig>(File.ReadAllText(ConfigFilePath))
                    ?? new GolemWorkspaceConfig();
                CrossOsPath.TranslateWorkspaceConfig(loaded, GolemRoot);
                _cachedReadOnlyConfig = loaded;
                _cachedConfigWriteTicks = ticks;
                _cachedConfigLength = len;
                return loaded;
            }
            catch
            {
                return _cachedReadOnlyConfig ?? new GolemWorkspaceConfig();
            }
        }
    }

    public void SaveConfig(GolemWorkspaceConfig config)
    {
        Directory.CreateDirectory(GolemRoot);
        config.UpdatedAtUtc = DateTime.UtcNow.ToString("O");
        string tmp = ConfigFilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(config, JsonOptions) + "\n");
        File.Move(tmp, ConfigFilePath, overwrite: true);
        lock (_configCacheLock)
        {
            _cachedReadOnlyConfig = null;
            _cachedConfigWriteTicks = 0;
            _cachedConfigLength = -1;
        }
    }

    public string GetLlmNotes() => LoadConfigReadOnly().LlmNotes ?? "";

    public void SetLlmNotes(string? notes)
    {
        GolemWorkspaceConfig config = LoadConfig();
        config.LlmNotes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
        SaveConfig(config);
    }

    public static string? FindManifestPath(string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot))
        {
            return null;
        }

        string direct = Path.Combine(projectRoot, ManifestFileName);
        if (File.Exists(direct)) return direct;

        string hidden = Path.Combine(projectRoot, ".golem", "project.json");
        if (File.Exists(hidden)) return hidden;

        return null;
    }

    public static GolemProjectManifest? TryReadManifest(string projectRoot, out string? manifestPath)
    {
        manifestPath = FindManifestPath(projectRoot);
        if (manifestPath is null) return null;

        try
        {
            return JsonSerializer.Deserialize<GolemProjectManifest>(File.ReadAllText(manifestPath));
        }
        catch
        {
            return null;
        }
    }

    public static string WriteManifest(string projectRoot, GolemProjectManifest manifest)
    {
        string fullRoot = Path.GetFullPath(projectRoot);
        Directory.CreateDirectory(fullRoot);

        var normalized = new GolemProjectManifest
        {
            SchemaVersion = manifest.SchemaVersion <= 0 ? 1 : manifest.SchemaVersion,
            Title = manifest.Title.Trim(),
            Platform = NormalizePlatformId(manifest.Platform) ?? PlatformIds.Ps2,
            Mode = string.IsNullOrWhiteSpace(manifest.Mode) ? "semantic" : manifest.Mode.Trim().ToLowerInvariant(),
            Slots = new ProjectSlotMap
            {
                RetailMedia = ToManifestSlotPath(fullRoot, manifest.Slots.RetailMedia),
                Recomp = ToManifestSlotPath(fullRoot, manifest.Slots.Recomp),
                Decomp = ToManifestSlotPath(fullRoot, manifest.Slots.Decomp),
                Port = ToManifestSlotPath(fullRoot, manifest.Slots.Port),
                Progress = ToManifestSlotPath(fullRoot, manifest.Slots.Progress)
            }
        };

        string path = Path.Combine(fullRoot, ManifestFileName);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(normalized, JsonOptions) + "\n");
        File.Move(tmp, path, overwrite: true);
        return path;
    }

    public static string? ResolveSlotPath(string projectRoot, string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return null;
        string trimmed = rawPath.Trim().Trim('"');
        if (CrossOsPath.IsForeignOsRootedPath(trimmed))
        {
            trimmed = CrossOsPath.TranslateForCurrentOs(trimmed, ToolchainManagerService.ResolveGolemRoot()) ?? trimmed;
        }
        string normalized = CrossOsPath.NormalizeSeparators(trimmed);
        if (Path.IsPathRooted(normalized))
        {
            return Path.GetFullPath(normalized);
        }
        return Path.GetFullPath(Path.Combine(projectRoot, normalized));
    }

    public static string? ToManifestSlotPath(string projectRoot, string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return null;
        string resolved = ResolveSlotPath(projectRoot, rawPath)!;
        string rootNorm = NormalizePathKey(projectRoot) + Path.DirectorySeparatorChar;
        string valNorm = NormalizePathKey(resolved);

        if (string.Equals(valNorm, NormalizePathKey(projectRoot), StringComparison.OrdinalIgnoreCase))
        {
            return ".";
        }
        if (valNorm.StartsWith(rootNorm, StringComparison.OrdinalIgnoreCase))
        {
            string rel = Path.GetRelativePath(projectRoot, resolved).Replace('\\', '/');
            return rel.StartsWith("./", StringComparison.Ordinal) || rel == "." ? rel : "./" + rel;
        }
        return resolved;
    }

    public static FolderInspectionResult InspectFolder(string folderPath)
    {
        string fullRoot = Path.GetFullPath(folderPath.Trim().Trim('"'));
        if (!Directory.Exists(fullRoot))
        {
            throw new DirectoryNotFoundException($"Folder does not exist: {fullRoot}");
        }

        string dirName = Path.GetFileName(fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(dirName)) dirName = fullRoot;

        GolemProjectManifest? existing = TryReadManifest(fullRoot, out string? manifestPath);
        if (existing is not null)
        {
            string plat = NormalizePlatformId(existing.Platform) ?? PlatformIds.Ps2;
            var slots = new ProjectSlotMap
            {
                RetailMedia = ResolveSlotPath(fullRoot, existing.Slots.RetailMedia),
                Recomp = ResolveSlotPath(fullRoot, existing.Slots.Recomp),
                Decomp = ResolveSlotPath(fullRoot, existing.Slots.Decomp),
                Port = ResolveSlotPath(fullRoot, existing.Slots.Port),
                Progress = ResolveSlotPath(fullRoot, existing.Slots.Progress)
            };
            SlotStatusSummary status = EvaluateSlotStatus(fullRoot, slots, manifestPath);
            return new FolderInspectionResult
            {
                RootPath = fullRoot,
                SuggestedTitle = string.IsNullOrWhiteSpace(existing.Title) ? dirName : existing.Title,
                DetectedPlatform = plat,
                PlatformConfidence = "manifest",
                SuggestedMode = string.IsNullOrWhiteSpace(existing.Mode) ? DefaultModeForPlatform(plat) : existing.Mode,
                ExistingManifestPath = manifestPath,
                DetectedSlots = slots,
                SlotStatus = status,
                Notes = [$"Loaded existing {Path.GetFileName(manifestPath)}"]
            };
        }

        var notes = new List<string>();
        var files = EnumerateBoundedFiles(fullRoot, maxDepth: 3);
        var dirs = EnumerateBoundedDirs(fullRoot, maxDepth: 2);

        bool hasN64Rom = files.Any(f => N64RomExts.Contains(Path.GetExtension(f)));
        bool hasRomInspect = File.Exists(Path.Combine(fullRoot, "docs", "rom_inspect.json"))
            || File.Exists(Path.Combine(fullRoot, "decomp", "docs", "rom_inspect.json"));
        bool hasRt64 = Directory.Exists(Path.Combine(fullRoot, "rt64"))
            || Directory.Exists(Path.Combine(fullRoot, "recomp", "rt64"));
        bool hasN64Recomp = files.Any(f => Path.GetFileName(f).Contains("n64recomp", StringComparison.OrdinalIgnoreCase));

        bool hasPs2Pcr = files.Any(f => f.EndsWith(Path.Combine("port", "gs", "pc", "pcr.cpp"), StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(f).Equals("pcr.cpp", StringComparison.OrdinalIgnoreCase));
        bool hasIcoPal = File.Exists(Path.Combine(fullRoot, "docs", "pal", "progress.json"))
            || File.Exists(Path.Combine(fullRoot, "decomp", "docs", "pal", "progress.json"));
        bool hasPs2ElfId = files.Any(f =>
        {
            string n = Path.GetFileName(f);
            return (n.StartsWith("SLUS_", StringComparison.OrdinalIgnoreCase)
                || n.StartsWith("SLES_", StringComparison.OrdinalIgnoreCase)
                || n.StartsWith("SLPS_", StringComparison.OrdinalIgnoreCase)
                || n.StartsWith("SCUS_", StringComparison.OrdinalIgnoreCase)
                || n.StartsWith("SCES_", StringComparison.OrdinalIgnoreCase)
                || n.StartsWith("SLPM_", StringComparison.OrdinalIgnoreCase))
                && !Directory.Exists(Path.Combine(fullRoot, "blackbox"));
        });
        bool hasOverlayCpp = files.Any(f => Path.GetFileName(f).Equals("overlay.cpp", StringComparison.OrdinalIgnoreCase));

        bool hasBlackboxPs1 = Directory.Exists(Path.Combine(fullRoot, "blackbox"));
        bool hasNativePort = Directory.Exists(Path.Combine(fullRoot, "native_port"));
        bool hasPs1Exe = hasBlackboxPs1 && Directory.EnumerateFiles(Path.Combine(fullRoot, "blackbox"))
            .Select(Path.GetFileName)
            .Any(n => n is not null && (n.StartsWith("SLUS", StringComparison.OrdinalIgnoreCase)
                || n.StartsWith("SLES", StringComparison.OrdinalIgnoreCase)
                || n.StartsWith("SLPS", StringComparison.OrdinalIgnoreCase)));

        bool hasPcTelemetry = File.Exists(Path.Combine(fullRoot, "decompiled", "ghidra_dump", "macro", "observer_telemetry.json"))
            || File.Exists(Path.Combine(fullRoot, "decompiled", "rosetta_pe_telemetry.json"))
            || File.Exists(Path.Combine(fullRoot, "decompiled", "readability_and_tu_report.json"))
            || Directory.Exists(Path.Combine(fullRoot, "decompiled", "ghidra_dump"));
        bool hasWinExe = Directory.EnumerateFiles(fullRoot).Any(f =>
        {
            string ext = Path.GetExtension(f);
            return ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".dll", StringComparison.OrdinalIgnoreCase);
        });

        string? detectedPlatform = null;
        string confidence = "unknown";

        if (hasN64Rom || hasRomInspect || hasRt64 || hasN64Recomp)
        {
            detectedPlatform = PlatformIds.N64;
            confidence = "high";
            notes.Add("Detected N64 markers (ROM / rom_inspect / RT64)");
        }
        else if (hasBlackboxPs1 || hasNativePort || hasPs1Exe)
        {
            detectedPlatform = PlatformIds.Ps1;
            confidence = "high";
            notes.Add("Detected PS1 markers (blackbox / native_port)");
        }
        else if (hasPs2Pcr || hasIcoPal || hasPs2ElfId || hasOverlayCpp)
        {
            detectedPlatform = PlatformIds.Ps2;
            confidence = "high";
            notes.Add("Detected PS2 markers (port/overlay / ELF ID / PAL progress)");
        }
        else if (hasPcTelemetry || (hasWinExe && !files.Any(f => DiscExts.Contains(Path.GetExtension(f)))))
        {
            detectedPlatform = PlatformIds.Pc;
            confidence = hasPcTelemetry ? "high" : "medium";
            notes.Add(hasPcTelemetry ? "Detected PC decompilation telemetry" : "Detected Win32 executable");
        }
        else
        {
            // Check splat yaml or ancestor folder names as medium hints
            string? splatPlatform = TryDetectPlatformFromSplat(files);
            if (splatPlatform is not null)
            {
                detectedPlatform = splatPlatform;
                confidence = "high";
                notes.Add($"Detected {splatPlatform.ToUpperInvariant()} from splat YAML");
            }
            else if (TryDetectPlatformFromAncestors(fullRoot) is string ancestorPlat)
            {
                detectedPlatform = ancestorPlat;
                confidence = "medium";
                notes.Add($"Inferred {ancestorPlat.ToUpperInvariant()} from parent folder path");
            }
            else if (files.Any(f => DiscExts.Contains(Path.GetExtension(f))))
            {
                detectedPlatform = PlatformIds.Ps2;
                confidence = "medium";
                notes.Add("Found disc image (.iso/.chd/.bin) — defaulted to PS2");
            }
        }

        string finalPlatform = detectedPlatform ?? PlatformIds.Ps2;

        // Detect slots
        string? recompSlot = FindFirstExistingDir(
            Path.Combine(fullRoot, "recomp"));

        string? decompSlot = FindDecompSlot(fullRoot, dirs);
        string? portSlot = FindPortSlot(fullRoot, dirs);
        string? mediaSlot = FindMediaSlot(fullRoot, files);
        string? progressSlot = FindProgressSlot(fullRoot, decompSlot);

        var detectedSlots = new ProjectSlotMap
        {
            RetailMedia = mediaSlot,
            Recomp = recompSlot,
            Decomp = decompSlot,
            Port = portSlot,
            Progress = progressSlot
        };

        bool isMatching = hasIcoPal
            || (recompSlot is null && (files.Any(f => f.Contains("matchings", StringComparison.OrdinalIgnoreCase))
                || files.Any(f => f.Contains("nonmatchings", StringComparison.OrdinalIgnoreCase))));
        string mode = finalPlatform == PlatformIds.Pc
            ? "mod"
            : (isMatching ? "matching" : "semantic");

        return new FolderInspectionResult
        {
            RootPath = fullRoot,
            SuggestedTitle = dirName,
            DetectedPlatform = finalPlatform,
            PlatformConfidence = confidence,
            SuggestedMode = mode,
            ExistingManifestPath = null,
            DetectedSlots = detectedSlots,
            SlotStatus = EvaluateSlotStatus(fullRoot, detectedSlots, null),
            Notes = notes
        };
    }

    public ConnectedProjectEntry ConnectProject(ConnectedProjectEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.RootPath))
        {
            throw new ArgumentException("Project root path is required.", nameof(entry));
        }

        string fullRoot = Path.GetFullPath(entry.RootPath.Trim().Trim('"'));
        if (!Directory.Exists(fullRoot))
        {
            throw new DirectoryNotFoundException($"Project folder does not exist: {fullRoot}");
        }

        string normPlat = NormalizePlatformId(entry.Platform) ?? PlatformIds.Ps2;
        string title = string.IsNullOrWhiteSpace(entry.Title)
            ? Path.GetFileName(fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            : entry.Title.Trim();
        string mode = string.IsNullOrWhiteSpace(entry.Mode) ? DefaultModeForPlatform(normPlat) : entry.Mode.Trim().ToLowerInvariant();

        var normalized = new ConnectedProjectEntry
        {
            Id = string.IsNullOrWhiteSpace(entry.Id) ? BuildProjectId(normPlat, fullRoot) : entry.Id,
            Title = title,
            Platform = normPlat,
            RootPath = fullRoot,
            Mode = mode,
            WriteLocalManifest = entry.WriteLocalManifest,
            Slots = new ProjectSlotMap
            {
                RetailMedia = ResolveSlotPath(fullRoot, entry.Slots.RetailMedia),
                Recomp = ResolveSlotPath(fullRoot, entry.Slots.Recomp),
                Decomp = ResolveSlotPath(fullRoot, entry.Slots.Decomp),
                Port = ResolveSlotPath(fullRoot, entry.Slots.Port),
                Progress = ResolveSlotPath(fullRoot, entry.Slots.Progress)
            },
            AddedAtUtc = string.IsNullOrWhiteSpace(entry.AddedAtUtc) ? DateTime.UtcNow.ToString("O") : entry.AddedAtUtc
        };

        if (normalized.WriteLocalManifest)
        {
            WriteManifest(fullRoot, new GolemProjectManifest
            {
                SchemaVersion = 1,
                Title = normalized.Title,
                Platform = normalized.Platform,
                Mode = normalized.Mode,
                Slots = normalized.Slots
            });
        }

        GolemWorkspaceConfig cfg = LoadConfig();
        string key = NormalizePathKey(fullRoot);
        cfg.ConnectedProjects.RemoveAll(p => string.Equals(NormalizePathKey(p.RootPath), key, StringComparison.OrdinalIgnoreCase));
        cfg.ConnectedProjects.Add(normalized);
        SaveConfig(cfg);
        return normalized;
    }

    public bool DisconnectProject(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) return false;
        string key = NormalizePathKey(rootPath);
        GolemWorkspaceConfig cfg = LoadConfig();
        int removed = cfg.ConnectedProjects.RemoveAll(p => string.Equals(NormalizePathKey(p.RootPath), key, StringComparison.OrdinalIgnoreCase));
        if (removed > 0)
        {
            SaveConfig(cfg);
            return true;
        }
        return false;
    }

    public WatchedRootEntry AddWatchedRoot(string rootPath, string? label = null)
    {
        string fullRoot = Path.GetFullPath(rootPath.Trim().Trim('"'));
        if (!Directory.Exists(fullRoot))
        {
            throw new DirectoryNotFoundException($"Watched folder does not exist: {fullRoot}");
        }

        GolemWorkspaceConfig cfg = LoadConfig();
        string key = NormalizePathKey(fullRoot);
        WatchedRootEntry? existing = cfg.WatchedRoots.FirstOrDefault(w =>
            string.Equals(NormalizePathKey(w.Path), key, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            existing.Enabled = true;
            if (!string.IsNullOrWhiteSpace(label)) existing.Label = label.Trim();
            SaveConfig(cfg);
            return existing;
        }

        string defaultLabel = Path.GetFileName(fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var created = new WatchedRootEntry
        {
            Path = fullRoot,
            Label = string.IsNullOrWhiteSpace(label) ? (string.IsNullOrWhiteSpace(defaultLabel) ? fullRoot : defaultLabel) : label.Trim(),
            Enabled = true,
            AddedAtUtc = DateTime.UtcNow.ToString("O")
        };
        cfg.WatchedRoots.Add(created);
        if (string.IsNullOrWhiteSpace(cfg.DefaultWorkspaceRoot))
        {
            cfg.DefaultWorkspaceRoot = fullRoot;
        }
        SaveConfig(cfg);
        return created;
    }

    public bool RemoveWatchedRoot(string rootPath)
    {
        string key = NormalizePathKey(rootPath);
        GolemWorkspaceConfig cfg = LoadConfig();
        int removed = cfg.WatchedRoots.RemoveAll(w => string.Equals(NormalizePathKey(w.Path), key, StringComparison.OrdinalIgnoreCase));
        if (removed > 0)
        {
            SaveConfig(cfg);
            return true;
        }
        return false;
    }

    public void ToggleWatchedRoot(string rootPath, bool enabled)
    {
        string key = NormalizePathKey(rootPath);
        GolemWorkspaceConfig cfg = LoadConfig();
        WatchedRootEntry? match = cfg.WatchedRoots.FirstOrDefault(w => string.Equals(NormalizePathKey(w.Path), key, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            match.Enabled = enabled;
            SaveConfig(cfg);
        }
    }

    public void SetDefaultWorkspaceRoot(string? path)
    {
        GolemWorkspaceConfig cfg = LoadConfig();
        cfg.DefaultWorkspaceRoot = string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path.Trim().Trim('"'));
        SaveConfig(cfg);
    }

    public void SetAutoDiscoverHubRoot(bool enabled)
    {
        GolemWorkspaceConfig cfg = LoadConfig();
        cfg.AutoDiscoverHubRoot = enabled;
        SaveConfig(cfg);
    }

    public ConnectedProjectEntry ScaffoldNewProject(
        string title,
        string platformId,
        string parentWorkspaceRoot,
        string? retailMediaSourcePath = null)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException("Project title is required.", nameof(title));
        }
        if (string.IsNullOrWhiteSpace(parentWorkspaceRoot))
        {
            throw new ArgumentException("Parent workspace folder is required.", nameof(parentWorkspaceRoot));
        }

        string normPlat = NormalizePlatformId(platformId) ?? PlatformIds.Ps2;
        string cleanTitle = title.Trim();
        string safeFolderTitle = SanitizeFolderName(cleanTitle);
        string parentFull = Path.GetFullPath(parentWorkspaceRoot.Trim().Trim('"'));

        string platFolder = normPlat switch
        {
            PlatformIds.N64 => "Nintendo 64",
            PlatformIds.Pc => "PC Games",
            PlatformIds.Ps1 => "PlayStation 1",
            _ => "PlayStation 2"
        };

        string projectRoot = Path.Combine(parentFull, platFolder, safeFolderTitle);
        Directory.CreateDirectory(projectRoot);
        Directory.CreateDirectory(Path.Combine(projectRoot, "releases"));

        var slots = new ProjectSlotMap();
        if (!string.IsNullOrWhiteSpace(retailMediaSourcePath))
        {
            string mediaFull = Path.GetFullPath(retailMediaSourcePath.Trim().Trim('"'));
            if (File.Exists(mediaFull) || Directory.Exists(mediaFull))
            {
                slots.RetailMedia = mediaFull;
            }
        }

        if (normPlat == PlatformIds.Pc)
        {
            string decompDir = Path.Combine(projectRoot, "decompiled");
            Directory.CreateDirectory(Path.Combine(decompDir, "ghidra_dump", "macro"));
            slots.Decomp = decompDir;
        }
        else if (normPlat == PlatformIds.Ps1)
        {
            string blackboxDir = Path.Combine(projectRoot, "blackbox");
            string decompDir = Path.Combine(projectRoot, "decomp");
            string portDir = Path.Combine(projectRoot, "native_port");
            Directory.CreateDirectory(blackboxDir);
            Directory.CreateDirectory(Path.Combine(decompDir, "docs", "progress"));
            Directory.CreateDirectory(Path.Combine(decompDir, "src"));
            Directory.CreateDirectory(Path.Combine(decompDir, "include"));
            Directory.CreateDirectory(portDir);
            slots.RetailMedia ??= blackboxDir;
            slots.Decomp = decompDir;
            slots.Port = portDir;
        }
        else
        {
            string decompDir = Path.Combine(projectRoot, "decomp");
            string recompDir = Path.Combine(projectRoot, "recomp");
            Directory.CreateDirectory(Path.Combine(decompDir, "docs", "progress"));
            Directory.CreateDirectory(Path.Combine(decompDir, "src"));
            Directory.CreateDirectory(Path.Combine(decompDir, "include"));
            Directory.CreateDirectory(Path.Combine(decompDir, "config"));
            Directory.CreateDirectory(Path.Combine(recompDir, "src"));
            slots.Decomp = decompDir;
            slots.Recomp = recompDir;
            if (normPlat == PlatformIds.Ps2)
            {
                string portDir = Path.Combine(projectRoot, "port");
                Directory.CreateDirectory(portDir);
                slots.Port = portDir;
            }
        }

        GolemWorkspaceConfig cfg = LoadConfig();
        if (string.IsNullOrWhiteSpace(cfg.DefaultWorkspaceRoot))
        {
            cfg.DefaultWorkspaceRoot = parentFull;
            SaveConfig(cfg);
        }

        return ConnectProject(new ConnectedProjectEntry
        {
            Title = cleanTitle,
            Platform = normPlat,
            RootPath = projectRoot,
            Mode = DefaultModeForPlatform(normPlat),
            WriteLocalManifest = true,
            Slots = slots
        });
    }

    public bool GetSearchFoldersRecursively()
        => LoadConfigReadOnly().SearchFoldersRecursively;

    public void SetSearchFoldersRecursively(bool enabled)
    {
        GolemWorkspaceConfig cfg = LoadConfig();
        if (cfg.SearchFoldersRecursively == enabled) return;
        cfg.SearchFoldersRecursively = enabled;
        SaveConfig(cfg);
    }

    public bool GetDownloadToolsAsNeeded()
        => LoadConfigReadOnly().DownloadToolsAsNeeded;

    public void SetDownloadToolsAsNeeded(bool enabled)
    {
        GolemWorkspaceConfig cfg = LoadConfig();
        if (cfg.DownloadToolsAsNeeded == enabled) return;
        cfg.DownloadToolsAsNeeded = enabled;
        SaveConfig(cfg);
    }

    public bool GetPinCustomToolchainFirst()
        => LoadConfigReadOnly().PinCustomToolchainFirst;

    public void SetPinCustomToolchainFirst(bool pinFirst)
    {
        GolemWorkspaceConfig cfg = LoadConfig();
        if (cfg.PinCustomToolchainFirst == pinFirst) return;
        cfg.PinCustomToolchainFirst = pinFirst;
        SaveConfig(cfg);
    }

    public bool GetHideFinishedGames()
        => LoadConfigReadOnly().HideFinishedGames;

    public void SetHideFinishedGames(bool hide)
    {
        GolemWorkspaceConfig cfg = LoadConfig();
        if (cfg.HideFinishedGames == hide) return;
        cfg.HideFinishedGames = hide;
        SaveConfig(cfg);
    }

    public string GetSteamGridDbApiKey()
        => (LoadConfigReadOnly().SteamGridDbApiKey ?? "").Trim();

    public void SetSteamGridDbApiKey(string? apiKey)
    {
        string? normalized = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
        GolemWorkspaceConfig cfg = LoadConfig();
        if (string.Equals(cfg.SteamGridDbApiKey, normalized, StringComparison.Ordinal)) return;
        cfg.SteamGridDbApiKey = normalized;
        SaveConfig(cfg);
    }

    public string EnsureBuildPeerId()
    {
        lock (_syncPinLock)
        {
            GolemWorkspaceConfig cfg = LoadConfig();
            cfg.HandheldSync ??= new HandheldSyncSettings();
            if (!string.IsNullOrWhiteSpace(cfg.HandheldSync.PeerId))
            {
                return cfg.HandheldSync.PeerId.Trim();
            }
            string id = Guid.NewGuid().ToString("N")[..12];
            cfg.HandheldSync.PeerId = id;
            SaveConfig(cfg);
            return id;
        }
    }

    public string GetConnectionPin()
    {
        lock (_syncPinLock)
        {
            GolemWorkspaceConfig cfg = LoadConfig();
            cfg.HandheldSync ??= new HandheldSyncSettings();
            string existing = (cfg.HandheldSync.ConnectionPin ?? "").Trim();
            if (existing.Length == 6 && existing.All(char.IsDigit))
            {
                return existing;
            }
            string pin = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
            cfg.HandheldSync.ConnectionPin = pin;
            SaveConfig(cfg);
            return pin;
        }
    }

    public string RegenerateConnectionPin()
    {
        lock (_syncPinLock)
        {
            GolemWorkspaceConfig cfg = LoadConfig();
            cfg.HandheldSync ??= new HandheldSyncSettings();
            string pin = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
            cfg.HandheldSync.ConnectionPin = pin;
            SaveConfig(cfg);
            return pin;
        }
    }

    public bool GetRequireConnectionPin()
        => LoadConfigReadOnly().HandheldSync?.RequireConnectionPin ?? true;

    public void SetRequireConnectionPin(bool enabled)
    {
        lock (_syncPinLock)
        {
            GolemWorkspaceConfig cfg = LoadConfig();
            cfg.HandheldSync ??= new HandheldSyncSettings();
            if (cfg.HandheldSync.RequireConnectionPin == enabled) return;
            cfg.HandheldSync.RequireConnectionPin = enabled;
            SaveConfig(cfg);
        }
    }

    public string GetBackupDeviceIp()
        => (LoadConfigReadOnly().HandheldSync?.ManualTargetHost ?? "").Trim();

    public void SetBackupDeviceIp(string? host)
    {
        string clean = (host ?? "").Trim();
        lock (_syncPinLock)
        {
            GolemWorkspaceConfig cfg = LoadConfig();
            cfg.HandheldSync ??= new HandheldSyncSettings();
            if (string.Equals(cfg.HandheldSync.ManualTargetHost, clean, StringComparison.Ordinal)) return;
            cfg.HandheldSync.ManualTargetHost = clean;
            SaveConfig(cfg);
        }
    }

    public IReadOnlyList<PairedPeerRecord> GetPairedPlayDevices()
    {
        lock (_syncPinLock)
        {
            return (LoadConfigReadOnly().HandheldSync?.PairedDevices ?? []).ToList();
        }
    }

    public PairedPeerRecord? GetPairedPlayDevice(string? peerId)
    {
        if (string.IsNullOrWhiteSpace(peerId)) return null;
        lock (_syncPinLock)
        {
            return (LoadConfigReadOnly().HandheldSync?.PairedDevices ?? [])
                .FirstOrDefault(p => string.Equals(p.PeerId, peerId.Trim(), StringComparison.OrdinalIgnoreCase));
        }
    }

    public bool IsValidPairToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return false;
        string trimmed = token.Trim();
        lock (_syncPinLock)
        {
            return (LoadConfigReadOnly().HandheldSync?.PairedDevices ?? [])
                .Any(p => !string.IsNullOrWhiteSpace(p.AuthToken)
                    && string.Equals(p.AuthToken, trimmed, StringComparison.Ordinal));
        }
    }

    public PairedPeerRecord AddOrUpdatePairedPlayDevice(
        string peerId,
        string alias,
        string? ip,
        int port = GolemSyncDefaults.DefaultPlayPort,
        string? explicitAuthToken = null)
    {
        lock (_syncPinLock)
        {
            GolemWorkspaceConfig cfg = LoadConfig();
            cfg.HandheldSync ??= new HandheldSyncSettings();
            cfg.HandheldSync.PairedDevices ??= [];

            string cleanId = string.IsNullOrWhiteSpace(peerId) ? Guid.NewGuid().ToString("N")[..12] : peerId.Trim();
            string cleanAlias = string.IsNullOrWhiteSpace(alias) ? "Golem" : alias.Trim();
            string cleanIp = (ip ?? "").Trim();
            int cleanPort = port > 0 ? port : GolemSyncDefaults.DefaultPlayPort;
            string cleanExplicitToken = (explicitAuthToken ?? "").Trim();

            PairedPeerRecord? existing = cfg.HandheldSync.PairedDevices
                .FirstOrDefault(p => string.Equals(p.PeerId, cleanId, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                existing = new PairedPeerRecord
                {
                    PeerId = cleanId,
                    Alias = cleanAlias,
                    AuthToken = !string.IsNullOrWhiteSpace(cleanExplicitToken)
                        ? cleanExplicitToken
                        : Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),
                    PairedAtUtc = DateTime.UtcNow.ToString("O"),
                    LastIp = cleanIp,
                    LastPort = cleanPort
                };
                cfg.HandheldSync.PairedDevices.Add(existing);
            }
            else
            {
                existing.Alias = cleanAlias;
                if (!string.IsNullOrWhiteSpace(cleanIp)) existing.LastIp = cleanIp;
                if (port > 0) existing.LastPort = cleanPort;
                if (!string.IsNullOrWhiteSpace(cleanExplicitToken))
                {
                    existing.AuthToken = cleanExplicitToken;
                }
                else if (string.IsNullOrWhiteSpace(existing.AuthToken))
                {
                    existing.AuthToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                }
            }

            SaveConfig(cfg);
            return existing;
        }
    }

    public void RemovePairedPlayDevice(string peerId)
    {
        if (string.IsNullOrWhiteSpace(peerId)) return;
        string cleanId = peerId.Trim();
        lock (_syncPinLock)
        {
            GolemWorkspaceConfig cfg = LoadConfig();
            cfg.HandheldSync ??= new HandheldSyncSettings();
            if (cfg.HandheldSync.PairedDevices is null || cfg.HandheldSync.PairedDevices.Count == 0) return;
            int removed = cfg.HandheldSync.PairedDevices.RemoveAll(p =>
                string.Equals(p.PeerId, cleanId, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                SaveConfig(cfg);
            }
        }
    }

    public PairedPeerRecord? GetPrimaryPlayDevice()
    {
        lock (_syncPinLock)
        {
            return (LoadConfigReadOnly().HandheldSync?.PairedDevices ?? [])
                .FirstOrDefault(p => p.IsPrimary);
        }
    }

    public bool SetPrimaryPlayDevice(string? peerId)
    {
        string cleanId = (peerId ?? "").Trim();
        lock (_syncPinLock)
        {
            GolemWorkspaceConfig cfg = LoadConfig();
            cfg.HandheldSync ??= new HandheldSyncSettings();
            cfg.HandheldSync.PairedDevices ??= [];

            bool matched = false;
            foreach (PairedPeerRecord p in cfg.HandheldSync.PairedDevices)
            {
                bool isTarget = !string.IsNullOrEmpty(cleanId)
                    && string.Equals(p.PeerId, cleanId, StringComparison.OrdinalIgnoreCase);
                p.IsPrimary = isTarget;
                if (isTarget) matched = true;
            }

            SaveConfig(cfg);
            return matched;
        }
    }

    public void ClearPairedPlayDevices()
    {
        lock (_syncPinLock)
        {
            GolemWorkspaceConfig cfg = LoadConfig();
            cfg.HandheldSync ??= new HandheldSyncSettings();
            if (cfg.HandheldSync.PairedDevices is { Count: 0 }) return;
            cfg.HandheldSync.PairedDevices.Clear();
            SaveConfig(cfg);
        }
    }

    public IReadOnlyList<CustomToolchainItem> GetCustomToolchainItems()
        => LoadConfigReadOnly().CustomToolchainItems ?? [];

    public CustomToolchainItem SaveCustomToolchainItem(CustomToolchainItem item)
    {
        GolemWorkspaceConfig cfg = LoadConfig();
        cfg.CustomToolchainItems ??= [];

        string cleanName = (item.Name ?? "").Trim();
        if (string.IsNullOrWhiteSpace(cleanName))
        {
            throw new ArgumentException("Tool name cannot be empty.", nameof(item));
        }

        string cleanId = (item.Id ?? "").Trim();
        if (string.IsNullOrWhiteSpace(cleanId))
        {
            string baseSlug = SlugifyToolId(cleanName);
            cleanId = $"custom-{baseSlug}";
            int suffix = 2;
            while (cfg.CustomToolchainItems.Any(x => string.Equals(x.Id, cleanId, StringComparison.OrdinalIgnoreCase)))
            {
                cleanId = $"custom-{baseSlug}-{suffix++}";
            }
        }

        var normalized = new CustomToolchainItem
        {
            Id = cleanId,
            Name = cleanName,
            Description = (item.Description ?? "").Trim(),
            SourceKind = string.IsNullOrWhiteSpace(item.SourceKind) ? "local" : item.SourceKind.Trim().ToLowerInvariant(),
            LocalPath = (item.LocalPath ?? "").Trim().Trim('"'),
            GitHubRepo = CustomToolchainItem.NormalizeGitHubRepo(item.GitHubRepo),
            AssetRegex = (item.AssetRegex ?? "").Trim(),
            DirectDownloadUrl = (item.DirectDownloadUrl ?? "").Trim(),
            PipPackages = (item.PipPackages ?? "").Trim(),
            WebsiteUrl = (item.WebsiteUrl ?? "").Trim(),
            AddedAtUtc = string.IsNullOrWhiteSpace(item.AddedAtUtc) ? DateTime.UtcNow.ToString("O") : item.AddedAtUtc
        };

        int existingIdx = cfg.CustomToolchainItems.FindIndex(x => string.Equals(x.Id, cleanId, StringComparison.OrdinalIgnoreCase));
        if (existingIdx >= 0)
        {
            cfg.CustomToolchainItems[existingIdx] = normalized;
        }
        else
        {
            cfg.CustomToolchainItems.Add(normalized);
        }

        SaveConfig(cfg);
        return normalized;
    }

    public bool RemoveCustomToolchainItem(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        GolemWorkspaceConfig cfg = LoadConfig();
        if (cfg.CustomToolchainItems is null || cfg.CustomToolchainItems.Count == 0) return false;
        int removed = cfg.CustomToolchainItems.RemoveAll(x => string.Equals(x.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
        if (removed <= 0) return false;
        SaveConfig(cfg);
        return true;
    }

    private static string SlugifyToolId(string name)
    {
        var sb = new System.Text.StringBuilder(name.Length);
        bool prevDash = false;
        foreach (char ch in name.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(ch);
                prevDash = false;
            }
            else if (!prevDash && sb.Length > 0)
            {
                sb.Append('-');
                prevDash = true;
            }
        }
        string result = sb.ToString().Trim('-');
        return string.IsNullOrWhiteSpace(result) ? "tool" : result;
    }

    private static readonly HashSet<string> StandardPcInternalSubdirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "bin32", "bin64", "binaries", "system", "game", "win32", "win64",
        "x86", "x64", "vanilla", "modded", "engine", "exe", "client", "retail",
        "unrealengine3", "release", "shipping"
    };

    private static readonly HashSet<string> SkipPcSmartScanDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "semantic", "recomp", "decomp", "pc port", "roms", "reference_library",
        "toolchain", "mods", "node_modules", ".git", ".vs", "__pycache__",
        "_CommonRedist", "redist", "DirectX", "DotNet", "Support", "__Installer",
        PcGameDeployService.BackupFolderName
    };

    private static PcGameScanResult? TryDetectSinglePcGameRoot(string dir)
    {
        try
        {
            PcGameScanResult scan = PcGameDeployService.ScanPcGameFolder(dir);
            if (scan.CandidateExes.Count == 0) return null;

            bool IsStandardInternalPath(string relPath)
            {
                string[] parts = relPath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length <= 1) return true;
                for (int i = 0; i < parts.Length - 1; i++)
                {
                    if (!StandardPcInternalSubdirs.Contains(parts[i]))
                    {
                        return false;
                    }
                }
                return true;
            }

            PcBinaryCandidate? gameExe = scan.CandidateExes.FirstOrDefault(c =>
                !PcGameDeployService.IsUtilityExeName(c.FileName) && IsStandardInternalPath(c.RelativePath));
            if (gameExe is null) return null;

            // Prefer the non-utility internal executable as recommended if Ranked #1 was outside internal subdirs
            if (scan.RecommendedExe is null || !IsStandardInternalPath(scan.RecommendedExe.RelativePath)
                || PcGameDeployService.IsUtilityExeName(scan.RecommendedExe.FileName))
            {
                scan.RecommendedExe = gameExe;
                scan.EngineDlls = PcGameDeployService.DiscoverSiblingDlls(scan.InstallDir, gameExe.RelativePath);
                scan.TotalDefaultBytes = gameExe.SizeBytes + scan.EngineDlls.Where(d => d.SelectedByDefault).Sum(d => d.SizeBytes);
            }
            return scan;
        }
        catch
        {
            return null;
        }
    }

    public static SmartGameFolderScanResult ScanGamesFolderSmart(
        string folderPath,
        GolemWorkspaceConfig? existingConfig = null,
        bool? recursiveOverride = null)
    {
        string fullRoot = Path.GetFullPath(folderPath.Trim().Trim('"'));
        if (!Directory.Exists(fullRoot))
        {
            throw new DirectoryNotFoundException($"Folder does not exist: {fullRoot}");
        }

        bool recursive = recursiveOverride ?? (existingConfig?.SearchFoldersRecursively ?? false);
        var existingPcDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var existingExePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (existingConfig is not null)
        {
            foreach (ConnectedRomEntry cr in existingConfig.ConnectedRoms)
            {
                if (!string.Equals(NormalizePlatformId(cr.Platform), PlatformIds.Pc, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrWhiteSpace(cr.SourceFolderPath)) existingPcDirs.Add(NormalizePathKey(cr.SourceFolderPath));
                if (!string.IsNullOrWhiteSpace(cr.OriginalSourcePath)) existingExePaths.Add(NormalizePathKey(cr.OriginalSourcePath));
                if (!string.IsNullOrWhiteSpace(cr.RomFilePath)) existingExePaths.Add(NormalizePathKey(cr.RomFilePath));
            }
        }

        bool hadSubdirs = false;
        try
        {
            foreach (string sub in Directory.GetDirectories(fullRoot))
            {
                string name = Path.GetFileName(sub);
                if (!SkipRomScanDirs.Contains(name) && !SkipPcSmartScanDirs.Contains(name) && !name.StartsWith(".", StringComparison.Ordinal))
                {
                    hadSubdirs = true;
                    break;
                }
            }
        }
        catch { }

        var pcCandidates = new List<DiscoveredPcGameCandidate>();
        var pcGameDirKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddPcCandidate(PcGameScanResult pcScan)
        {
            PcBinaryCandidate mainExe = pcScan.RecommendedExe ?? pcScan.CandidateExes[0];
            var selectedBins = new List<string> { mainExe.RelativePath };
            selectedBins.AddRange(pcScan.EngineDlls.Where(d => d.SelectedByDefault).Select(d => d.RelativePath));

            string relDisplay = Path.GetRelativePath(fullRoot, pcScan.InstallDir);
            if (string.IsNullOrWhiteSpace(relDisplay) || relDisplay == ".")
            {
                relDisplay = Path.GetFileName(pcScan.InstallDir);
            }

            string installKey = NormalizePathKey(pcScan.InstallDir);
            string exeFullKey = NormalizePathKey(mainExe.FullPath);
            pcCandidates.Add(new DiscoveredPcGameCandidate
            {
                Title = pcScan.SuggestedTitle,
                InstallDir = pcScan.InstallDir,
                RelativeDisplayPath = relDisplay,
                MainExeRelative = mainExe.RelativePath,
                SelectedBinaries = selectedBins,
                Architecture = mainExe.Architecture,
                SizeBytes = pcScan.TotalDefaultBytes > 0 ? pcScan.TotalDefaultBytes : mainExe.SizeBytes,
                AlreadyConnected = existingPcDirs.Contains(installKey) || existingExePaths.Contains(exeFullKey),
                ScanResult = pcScan
            });

            pcGameDirKeys.Add(installKey);
            try
            {
                foreach (string sub in Directory.EnumerateDirectories(pcScan.InstallDir, "*", SearchOption.AllDirectories))
                {
                    pcGameDirKeys.Add(NormalizePathKey(sub));
                }
            }
            catch { }
        }

        PcGameScanResult? rootPc = TryDetectSinglePcGameRoot(fullRoot);
        if (rootPc is not null)
        {
            AddPcCandidate(rootPc);
        }
        else if (recursive)
        {
            var pcQueue = new Queue<(string Dir, int Depth)>();
            pcQueue.Enqueue((fullRoot, 0));
            while (pcQueue.Count > 0)
            {
                (string dir, int depth) = pcQueue.Dequeue();
                if (depth >= 4) continue;
                string[] subs;
                try { subs = Directory.GetDirectories(dir); }
                catch { continue; }

                foreach (string sub in subs.OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                {
                    string name = Path.GetFileName(sub);
                    if (SkipRomScanDirs.Contains(name) || SkipPcSmartScanDirs.Contains(name) || name.StartsWith(".", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    PcGameScanResult? pcSub = TryDetectSinglePcGameRoot(sub);
                    if (pcSub is not null)
                    {
                        AddPcCandidate(pcSub);
                    }
                    else
                    {
                        pcQueue.Enqueue((sub, depth + 1));
                    }
                }
            }
        }

        RomFolderScanResult romScan = ScanRomsFolder(
            fullRoot,
            existingConfig,
            recursive: recursive && rootPc is null,
            pcGameDirKeys: pcGameDirKeys);

        return new SmartGameFolderScanResult
        {
            FolderPath = fullRoot,
            RecursiveUsed = recursive,
            HadSubdirectories = hadSubdirs,
            RomCandidates = romScan.Candidates,
            PcGameCandidates = pcCandidates
                .OrderBy(p => p.Title, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            IgnoredFileCount = romScan.IgnoredNonRomCount
        };
    }

    public static RomFolderScanResult ScanRomsFolder(
        string folderPath,
        GolemWorkspaceConfig? existingConfig = null,
        bool recursive = false,
        IReadOnlySet<string>? pcGameDirKeys = null)
    {
        string fullRoot = Path.GetFullPath(folderPath.Trim().Trim('"'));
        if (!Directory.Exists(fullRoot))
        {
            throw new DirectoryNotFoundException($"ROMs folder does not exist: {fullRoot}");
        }

        var existingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (existingConfig is not null)
        {
            foreach (ConnectedRomEntry cr in existingConfig.ConnectedRoms)
            {
                if (!string.IsNullOrWhiteSpace(cr.OriginalSourcePath)) existingPaths.Add(NormalizePathKey(cr.OriginalSourcePath));
                if (!string.IsNullOrWhiteSpace(cr.RomFilePath)) existingPaths.Add(NormalizePathKey(cr.RomFilePath));
            }
        }

        var allDirs = new List<string> { fullRoot };
        if (recursive)
        {
            var dirQueue = new Queue<(string Dir, int Depth)>();
            dirQueue.Enqueue((fullRoot, 0));
            while (dirQueue.Count > 0)
            {
                (string dir, int depth) = dirQueue.Dequeue();
                if (depth >= 4) continue;
                try
                {
                    foreach (string sub in Directory.GetDirectories(dir))
                    {
                        string name = Path.GetFileName(sub);
                        if (SkipRomScanDirs.Contains(name) || name.StartsWith(".", StringComparison.Ordinal)) continue;
                        allDirs.Add(sub);
                        dirQueue.Enqueue((sub, depth + 1));
                    }
                }
                catch { }
            }
        }

        var candidates = new List<DiscoveredRomCandidate>();
        int ignoredCount = 0;

        foreach (string dir in allDirs)
        {
            bool isInsidePcGame = pcGameDirKeys is not null && pcGameDirKeys.Contains(NormalizePathKey(dir));
            string[] files;
            try { files = Directory.GetFiles(dir); }
            catch { continue; }

            var consumedByCue = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var cueFiles = files.Where(f => Path.GetExtension(f).Equals(".cue", StringComparison.OrdinalIgnoreCase))
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (string cuePath in cueFiles)
            {
                List<string> companions = ParseCueCompanionFiles(cuePath, dir);
                foreach (string c in companions)
                {
                    consumedByCue.Add(c);
                }

                long totalBytes = SafeFileLength(cuePath) + companions.Sum(SafeFileLength);
                string rel = Path.GetRelativePath(fullRoot, cuePath);
                string plat = DetectRomPlatform(cuePath, rel, totalBytes);
                candidates.Add(new DiscoveredRomCandidate
                {
                    RomName = Path.GetFileNameWithoutExtension(cuePath),
                    FileName = Path.GetFileName(cuePath),
                    FullPath = Path.GetFullPath(cuePath),
                    RelativeDisplayPath = rel,
                    DetectedPlatform = plat,
                    SizeBytes = totalBytes,
                    CompanionFiles = companions,
                    AlreadyConnected = existingPaths.Contains(NormalizePathKey(cuePath))
                });
            }

            var multiDiscGroups = new Dictionary<(string BaseName, string Ext), List<(int DiscNum, string FilePath, long SizeBytes)>>();
            string dirUpper = dir.ToUpperInvariant();
            bool isVitaDir = dirUpper.Contains("PS VITA", StringComparison.Ordinal)
                || dirUpper.Contains("PSVITA", StringComparison.Ordinal)
                || dirUpper.Contains("PLAYSTATION VITA", StringComparison.Ordinal)
                || Path.GetFileName(dir).Equals("vita", StringComparison.OrdinalIgnoreCase);

            foreach (string file in files.OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                if (consumedByCue.Contains(file)) continue;
                string ext = Path.GetExtension(file);
                if (ext.Equals(".cue", StringComparison.OrdinalIgnoreCase)) continue;

                bool isVitaZip = ext.Equals(".zip", StringComparison.OrdinalIgnoreCase) && isVitaDir;
                if (!StrictRomScanExts.Contains(ext) && !isVitaZip)
                {
                    ignoredCount++;
                    continue;
                }

                if (isInsidePcGame
                    && (ext.Equals(".bin", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".img", StringComparison.OrdinalIgnoreCase)))
                {
                    ignoredCount++;
                    continue;
                }

                long sizeBytes = SafeFileLength(file);
                if (ext.Equals(".bin", StringComparison.OrdinalIgnoreCase) && sizeBytes < 1024L * 1024L)
                {
                    ignoredCount++;
                    continue;
                }

                string stem = Path.GetFileNameWithoutExtension(file);
                Match discMatch = MultiDiscFileRegex.Match(stem);
                if (discMatch.Success && int.TryParse(discMatch.Groups["num"].Value, out int discNum))
                {
                    string cleanBase = (discMatch.Groups["base"].Value + discMatch.Groups["rest"].Value).Trim();
                    string normExt = ext.ToLowerInvariant();
                    var key = (cleanBase, normExt);
                    if (!multiDiscGroups.TryGetValue(key, out List<(int DiscNum, string FilePath, long SizeBytes)>? group))
                    {
                        group = [];
                        multiDiscGroups[key] = group;
                    }
                    group.Add((discNum, file, sizeBytes));
                    continue;
                }

                string rel = Path.GetRelativePath(fullRoot, file);
                string plat = DetectRomPlatform(file, rel, sizeBytes);
                candidates.Add(new DiscoveredRomCandidate
                {
                    RomName = stem,
                    FileName = Path.GetFileName(file),
                    FullPath = Path.GetFullPath(file),
                    RelativeDisplayPath = rel,
                    DetectedPlatform = plat,
                    SizeBytes = sizeBytes,
                    CompanionFiles = [],
                    AlreadyConnected = existingPaths.Contains(NormalizePathKey(file))
                });
            }

            foreach (((string cleanBase, _), List<(int DiscNum, string FilePath, long SizeBytes)> discs) in multiDiscGroups)
            {
                List<(int DiscNum, string FilePath, long SizeBytes)> orderedDiscs = discs
                    .OrderBy(d => d.DiscNum)
                    .ThenBy(d => d.FilePath, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                string primaryPath = Path.GetFullPath(orderedDiscs[0].FilePath);
                List<string> companions = orderedDiscs.Skip(1).Select(d => Path.GetFullPath(d.FilePath)).ToList();
                long totalBytes = orderedDiscs.Sum(d => d.SizeBytes);
                string rel = Path.GetRelativePath(fullRoot, primaryPath);
                string plat = DetectRomPlatform(primaryPath, rel, totalBytes);
                bool alreadyConnected = existingPaths.Contains(NormalizePathKey(primaryPath))
                    || companions.Any(c => existingPaths.Contains(NormalizePathKey(c)));

                candidates.Add(new DiscoveredRomCandidate
                {
                    RomName = cleanBase,
                    FileName = Path.GetFileName(primaryPath),
                    FullPath = primaryPath,
                    RelativeDisplayPath = rel,
                    DetectedPlatform = plat,
                    SizeBytes = totalBytes,
                    CompanionFiles = companions,
                    AlreadyConnected = alreadyConnected
                });
            }
        }

        List<DiscoveredRomCandidate> ordered = candidates
            .OrderBy(c => c.RomName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.FileName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new RomFolderScanResult
        {
            FolderPath = fullRoot,
            Candidates = ordered,
            IgnoredNonRomCount = ignoredCount,
            TotalCandidateBytes = ordered.Sum(c => c.SizeBytes)
        };
    }

    public (string SemanticDir, string PcPortDir) EnsureGameWorkingDirs(string romName, string platformId)
    {
        EnsureWorkingEnvironmentDirs();
        string normPlat = NormalizePlatformId(platformId) ?? PlatformIds.Ps2;
        string safeName = SanitizeFolderName(romName);
        if (string.IsNullOrWhiteSpace(safeName)) safeName = "Untitled_ROM";

        string semanticDir = Path.Combine(SemanticRoot, safeName);
        string pcPortDir = Path.Combine(PcPortRoot, safeName);

        // Mirror real-world decomp/ & recomp/ structure under semantic/<RomName>/
        string decompDir = Path.Combine(semanticDir, "decomp");
        Directory.CreateDirectory(Path.Combine(decompDir, "asm"));
        Directory.CreateDirectory(Path.Combine(decompDir, "baserom"));
        Directory.CreateDirectory(Path.Combine(decompDir, "bridge"));
        Directory.CreateDirectory(Path.Combine(decompDir, "build"));
        Directory.CreateDirectory(Path.Combine(decompDir, "config"));
        Directory.CreateDirectory(Path.Combine(decompDir, "dataset"));
        Directory.CreateDirectory(Path.Combine(decompDir, "docs", "progress"));
        Directory.CreateDirectory(Path.Combine(decompDir, "include"));
        Directory.CreateDirectory(Path.Combine(decompDir, "src", "game"));
        Directory.CreateDirectory(Path.Combine(decompDir, "tools"));

        if (normPlat == PlatformIds.N64)
        {
            Directory.CreateDirectory(Path.Combine(decompDir, "src", "libultra"));
        }
        else if (normPlat == PlatformIds.Ps1)
        {
            Directory.CreateDirectory(Path.Combine(decompDir, "src", "psyq"));
        }
        else if (normPlat == PlatformIds.Pc)
        {
            Directory.CreateDirectory(Path.Combine(semanticDir, "intake"));
        }
        else
        {
            Directory.CreateDirectory(Path.Combine(decompDir, "src", "sce"));
        }

        if (normPlat != PlatformIds.Pc)
        {
            string recompDir = Path.Combine(semanticDir, "recomp");
            Directory.CreateDirectory(Path.Combine(recompDir, "src"));
            Directory.CreateDirectory(Path.Combine(recompDir, "output"));
            if (normPlat == PlatformIds.Ps2)
            {
                Directory.CreateDirectory(Path.Combine(recompDir, "disc"));
            }
        }

        // Mirror real-world port repo structure under pc port/<RomName>/
        Directory.CreateDirectory(Path.Combine(pcPortDir, "cmake"));
        Directory.CreateDirectory(Path.Combine(pcPortDir, "game"));
        Directory.CreateDirectory(Path.Combine(pcPortDir, "out"));
        Directory.CreateDirectory(Path.Combine(pcPortDir, "patches"));
        Directory.CreateDirectory(Path.Combine(pcPortDir, "port"));
        Directory.CreateDirectory(Path.Combine(pcPortDir, "third_party"));
        Directory.CreateDirectory(Path.Combine(pcPortDir, "tools"));
        Directory.CreateDirectory(Path.Combine(pcPortDir, "userdata", "memcard"));
        Directory.CreateDirectory(Path.Combine(pcPortDir, "releases"));

        return (semanticDir, pcPortDir);
    }

    public void RememberRomSourceFolder(string folderPath)
    {
        string full = Path.GetFullPath(folderPath.Trim().Trim('"'));
        if (!Directory.Exists(full)) return;

        GolemWorkspaceConfig cfg = LoadConfig();
        string key = NormalizePathKey(full);
        RomSourceFolderEntry? existing = cfg.RomSourceFolders.FirstOrDefault(r =>
            string.Equals(NormalizePathKey(r.Path), key, StringComparison.OrdinalIgnoreCase));

        string now = DateTime.UtcNow.ToString("O");
        if (existing is not null)
        {
            existing.LastScannedUtc = now;
        }
        else
        {
            string lbl = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            cfg.RomSourceFolders.Add(new RomSourceFolderEntry
            {
                Path = full,
                Label = string.IsNullOrWhiteSpace(lbl) ? full : lbl,
                AddedAtUtc = now,
                LastScannedUtc = now
            });
        }
        SaveConfig(cfg);
    }

    public bool ForgetRomSourceFolder(string folderPath)
    {
        string key = NormalizePathKey(folderPath);
        GolemWorkspaceConfig cfg = LoadConfig();
        int removed = cfg.RomSourceFolders.RemoveAll(r =>
            string.Equals(NormalizePathKey(r.Path), key, StringComparison.OrdinalIgnoreCase));
        if (removed > 0)
        {
            SaveConfig(cfg);
            return true;
        }
        return false;
    }

    public List<ConnectedRomEntry> LinkRomsInPlace(
        string sourceFolderPath,
        IReadOnlyList<DiscoveredRomCandidate> selectedCandidates)
    {
        string fullSource = Path.GetFullPath(sourceFolderPath.Trim().Trim('"'));
        RememberRomSourceFolder(fullSource);
        EnsureWorkingEnvironmentDirs();

        GolemWorkspaceConfig cfg = LoadConfig();
        var added = new List<ConnectedRomEntry>();
        string now = DateTime.UtcNow.ToString("O");

        foreach (DiscoveredRomCandidate cand in selectedCandidates)
        {
            string plat = NormalizePlatformId(cand.DetectedPlatform) ?? PlatformIds.Ps2;
            string uniqueStem = ResolveUniqueRomStem(cfg, cand);
            (string semDir, string portDir) = EnsureGameWorkingDirs(uniqueStem, plat);

            string candFull = Path.GetFullPath(cand.FullPath);
            ConnectedRomEntry? existing = cfg.ConnectedRoms.FirstOrDefault(r =>
                string.Equals(NormalizePathKey(r.OriginalSourcePath), NormalizePathKey(candFull), StringComparison.OrdinalIgnoreCase)
                || string.Equals(NormalizePathKey(r.RomFilePath), NormalizePathKey(candFull), StringComparison.OrdinalIgnoreCase));

            var entry = existing ?? new ConnectedRomEntry();
            entry.Id = string.IsNullOrWhiteSpace(entry.Id) ? BuildProjectId(plat, Path.GetFileName(candFull)) : entry.Id;
            entry.RomName = uniqueStem;
            entry.Title = uniqueStem;
            entry.Platform = plat;
            entry.RomFilePath = candFull;
            entry.OriginalSourcePath = candFull;
            entry.SourceFolderPath = fullSource;
            entry.IsCopiedToGolem = false;
            entry.CompanionFiles = cand.CompanionFiles.Select(Path.GetFullPath).ToList();
            entry.SizeBytes = cand.SizeBytes;
            CodeSizeEstimate? est = BinaryCodeEstimatorService.EstimateForRom(plat, candFull, entry.CompanionFiles);
            if (est is not null && est.EstimatedCodeBytes > 0)
            {
                entry.EstimatedCodeBytes = est.EstimatedCodeBytes;
                entry.EstimatedCodeSource = est.SourceLabel;
                entry.EstimatedCodeVersion = BinaryCodeEstimatorService.EstimatorVersion;
                entry.EstimatedSdkBytes = est.EstimatedSdkBytes;
                entry.EstimatedFunctionCount = est.EstimatedFunctionCount;
                entry.DetectedMiddleware = est.DetectedMiddleware is { Count: > 0 } ? est.DetectedMiddleware.ToList() : [];
            }
            entry.SemanticDir = semDir;
            entry.PcPortDir = portDir;
            entry.AddedAtUtc ??= now;

            if (existing is null) cfg.ConnectedRoms.Add(entry);
            added.Add(entry);
        }

        SaveConfig(cfg);
        return added;
    }

    public async Task<List<ConnectedRomEntry>> LinkRomsInPlaceAsync(
        string sourceFolderPath,
        IReadOnlyList<DiscoveredRomCandidate> selectedCandidates,
        IProgress<RomCopyProgress>? progress,
        CancellationToken ct)
    {
        string fullSource = Path.GetFullPath(sourceFolderPath.Trim().Trim('"'));
        RememberRomSourceFolder(fullSource);
        EnsureWorkingEnvironmentDirs();

        GolemWorkspaceConfig cfg = LoadConfig();
        var added = new List<ConnectedRomEntry>();
        string now = DateTime.UtcNow.ToString("O");
        int totalCount = Math.Max(1, selectedCandidates.Count);

        for (int i = 0; i < selectedCandidates.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            DiscoveredRomCandidate cand = selectedCandidates[i];
            string candKey = NormalizePathKey(cand.FullPath);
            string plat = NormalizePlatformId(cand.DetectedPlatform) ?? PlatformIds.Ps2;

            progress?.Report(new RomCopyProgress(
                i + 1,
                totalCount,
                cand.FileName,
                Math.Clamp(100.0 * (i + 0.2) / totalCount, 0, 99),
                $"Linking {cand.RomName} ({i + 1}/{totalCount})...",
                ItemKey: candKey,
                ItemPercent: 20,
                ItemPhase: "Linking..."));

            string uniqueStem = ResolveUniqueRomStem(cfg, cand);
            (string semDir, string portDir) = EnsureGameWorkingDirs(uniqueStem, plat);

            string candFull = Path.GetFullPath(cand.FullPath);
            ConnectedRomEntry? existing = cfg.ConnectedRoms.FirstOrDefault(r =>
                string.Equals(NormalizePathKey(r.OriginalSourcePath), NormalizePathKey(candFull), StringComparison.OrdinalIgnoreCase)
                || string.Equals(NormalizePathKey(r.RomFilePath), NormalizePathKey(candFull), StringComparison.OrdinalIgnoreCase));

            var entry = existing ?? new ConnectedRomEntry();
            entry.Id = string.IsNullOrWhiteSpace(entry.Id) ? BuildProjectId(plat, Path.GetFileName(candFull)) : entry.Id;
            entry.RomName = uniqueStem;
            entry.Title = uniqueStem;
            entry.Platform = plat;
            entry.RomFilePath = candFull;
            entry.OriginalSourcePath = candFull;
            entry.SourceFolderPath = fullSource;
            entry.IsCopiedToGolem = false;
            entry.CompanionFiles = cand.CompanionFiles.Select(Path.GetFullPath).ToList();
            entry.SizeBytes = cand.SizeBytes;
            entry.SemanticDir = semDir;
            entry.PcPortDir = portDir;
            entry.AddedAtUtc ??= now;

            progress?.Report(new RomCopyProgress(
                i + 1,
                totalCount,
                cand.FileName,
                Math.Clamp(100.0 * (i + 0.5) / totalCount, 0, 99),
                $"Estimating code size for {cand.RomName} ({i + 1}/{totalCount})...",
                ItemKey: candKey,
                ItemPercent: 50,
                ItemPhase: "Estimating code size..."));

            CodeSizeEstimate? est = await Task.Run(
                () => BinaryCodeEstimatorService.EstimateForRom(plat, candFull, entry.CompanionFiles),
                ct).ConfigureAwait(false);
            if (est is not null && est.EstimatedCodeBytes > 0)
            {
                entry.EstimatedCodeBytes = est.EstimatedCodeBytes;
                entry.EstimatedCodeSource = est.SourceLabel;
                entry.EstimatedCodeVersion = BinaryCodeEstimatorService.EstimatorVersion;
                entry.EstimatedSdkBytes = est.EstimatedSdkBytes;
                entry.EstimatedFunctionCount = est.EstimatedFunctionCount;
                entry.DetectedMiddleware = est.DetectedMiddleware is { Count: > 0 } ? est.DetectedMiddleware.ToList() : [];
            }

            if (existing is null) cfg.ConnectedRoms.Add(entry);
            added.Add(entry);

            string donePhase = est is not null && est.EstimatedCodeBytes > 0
                ? $"Done · ~{ToolchainManagerService.FormatBytes(est.EstimatedCodeBytes)} code"
                : "Done";
            progress?.Report(new RomCopyProgress(
                i + 1,
                totalCount,
                cand.FileName,
                Math.Clamp(100.0 * (i + 1) / totalCount, 0, 100),
                $"Linked {cand.RomName} ({i + 1}/{totalCount})",
                ItemKey: candKey,
                ItemPercent: 100,
                ItemPhase: donePhase,
                EstimatedCodeBytes: est?.EstimatedCodeBytes));
        }

        SaveConfig(cfg);
        progress?.Report(new RomCopyProgress(selectedCandidates.Count, selectedCandidates.Count, "", 100,
            $"Linked {added.Count} ROM(s) into Golem."));
        return added;
    }

    public Task<ConnectedRomEntry> ConnectPcGameFolderAsync(
        string installDir,
        string title,
        string mainExeRelativePath,
        IReadOnlyList<string> selectedRelativeBinaries)
        => Task.Run(() => ConnectPcGameFolder(installDir, title, mainExeRelativePath, selectedRelativeBinaries));

    public ConnectedRomEntry ConnectPcGameFolder(
        string installDir,
        string title,
        string mainExeRelativePath,
        IReadOnlyList<string> selectedRelativeBinaries)
    {
        string fullInstall = Path.GetFullPath(installDir.Trim().Trim('"'));
        if (!Directory.Exists(fullInstall))
        {
            throw new DirectoryNotFoundException($"PC game folder does not exist: {fullInstall}");
        }

        string cleanTitle = string.IsNullOrWhiteSpace(title)
            ? Path.GetFileName(fullInstall.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            : title.Trim();
        if (string.IsNullOrWhiteSpace(cleanTitle)) cleanTitle = "PC Game";

        string safeStem = SanitizeFolderName(cleanTitle);
        (string semDir, string portDir) = EnsureGameWorkingDirs(safeStem, PlatformIds.Pc);
        Directory.CreateDirectory(Path.Combine(portDir, "src"));
        Directory.CreateDirectory(Path.Combine(portDir, "deploy"));

        PcIntakeManifest intake = PcGameDeployService.SnapshotBinariesToIntake(
            fullInstall, semDir, cleanTitle, mainExeRelativePath, selectedRelativeBinaries);

        string mainExeFull = Path.GetFullPath(Path.Combine(fullInstall, intake.MainExeRelative.Replace('/', Path.DirectorySeparatorChar)));
        long totalBytes = intake.Binaries.Sum(b => b.SizeBytes);

        GolemWorkspaceConfig cfg = LoadConfig();
        ConnectedRomEntry? existing = cfg.ConnectedRoms.FirstOrDefault(r =>
            string.Equals(r.Platform, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase)
            && (string.Equals(NormalizePathKey(r.SourceFolderPath), NormalizePathKey(fullInstall), StringComparison.OrdinalIgnoreCase)
                || string.Equals(r.Title, cleanTitle, StringComparison.OrdinalIgnoreCase)));

        var entry = existing ?? new ConnectedRomEntry();
        entry.Id = string.IsNullOrWhiteSpace(entry.Id) ? BuildProjectId(PlatformIds.Pc, fullInstall) : entry.Id;
        entry.RomName = safeStem;
        entry.Title = cleanTitle;
        entry.Platform = PlatformIds.Pc;
        entry.RomFilePath = mainExeFull;
        entry.OriginalSourcePath = mainExeFull;
        entry.SourceFolderPath = fullInstall;
        entry.IsCopiedToGolem = false;
        entry.CompanionFiles = intake.Binaries
            .Where(b => !string.Equals(b.RelativePath, intake.MainExeRelative, StringComparison.OrdinalIgnoreCase))
            .Select(b => Path.GetFullPath(Path.Combine(fullInstall, b.RelativePath.Replace('/', Path.DirectorySeparatorChar))))
            .ToList();
        entry.SizeBytes = totalBytes;
        if (intake.EstimatedCodeBytes is > 0)
        {
            entry.EstimatedCodeBytes = intake.EstimatedCodeBytes.Value;
            entry.EstimatedCodeSource = intake.EstimatedCodeSource;
            entry.EstimatedCodeVersion = BinaryCodeEstimatorService.EstimatorVersion;
            entry.EstimatedSdkBytes = intake.EstimatedSdkBytes ?? 0;
            entry.EstimatedFunctionCount = intake.EstimatedFunctionCount ?? 0;
            entry.DetectedMiddleware = intake.DetectedMiddleware?.ToList() ?? [];
        }
        entry.SemanticDir = semDir;
        entry.PcPortDir = portDir;
        entry.AddedAtUtc ??= DateTime.UtcNow.ToString("O");

        if (existing is null)
        {
            cfg.ConnectedRoms.Add(entry);
        }

        SaveConfig(cfg);
        return entry;
    }

    public async Task<List<ConnectedRomEntry>> CopyRomsIntoGolemAsync(
        string sourceFolderPath,
        IReadOnlyList<DiscoveredRomCandidate> selectedCandidates,
        IProgress<RomCopyProgress>? progress,
        CancellationToken ct)
    {
        string fullSource = Path.GetFullPath(sourceFolderPath.Trim().Trim('"'));
        RememberRomSourceFolder(fullSource);
        EnsureWorkingEnvironmentDirs();

        GolemWorkspaceConfig cfg = LoadConfig();
        var copiedEntries = new List<ConnectedRomEntry>();
        long totalBytes = Math.Max(1L, selectedCandidates.Sum(c => c.SizeBytes));
        long completedBytes = 0L;
        string now = DateTime.UtcNow.ToString("O");

        for (int i = 0; i < selectedCandidates.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            DiscoveredRomCandidate cand = selectedCandidates[i];
            string candKey = NormalizePathKey(cand.FullPath);
            long candTotalBytes = Math.Max(1L, cand.SizeBytes);
            long candCopiedBytes = 0L;
            string plat = NormalizePlatformId(cand.DetectedPlatform) ?? PlatformIds.Ps2;
            string uniqueStem = ResolveUniqueRomStem(cfg, cand);
            (string semDir, string portDir) = EnsureGameWorkingDirs(uniqueStem, plat);

            string destMainPath;
            var destCompanions = new List<string>();

            string consoleRomsDir = GetRomsConsoleDir(plat);
            Directory.CreateDirectory(consoleRomsDir);

            if (cand.CompanionFiles.Count > 0)
            {
                string cueDir = Path.Combine(consoleRomsDir, SanitizeFolderName(uniqueStem));
                Directory.CreateDirectory(cueDir);
                destMainPath = Path.Combine(cueDir, Path.GetFileName(cand.FullPath));
                await CopySingleFileAtomicAsync(cand.FullPath, destMainPath, (delta) =>
                {
                    double pct = 100.0 * (completedBytes + delta) / totalBytes;
                    double itemPct = 85.0 * (candCopiedBytes + delta) / candTotalBytes;
                    double rawPct = 100.0 * (candCopiedBytes + delta) / candTotalBytes;
                    progress?.Report(new RomCopyProgress(i + 1, selectedCandidates.Count, cand.FileName, Math.Clamp(pct, 0, 100),
                        $"Copying {cand.FileName} ({i + 1}/{selectedCandidates.Count})...",
                        ItemKey: candKey,
                        ItemPercent: Math.Clamp(itemPct, 0, 85),
                        ItemPhase: $"Copying {Math.Clamp(rawPct, 0, 100):0}%..."));
                }, ct).ConfigureAwait(false);
                long mainLen = SafeFileLength(cand.FullPath);
                completedBytes += mainLen;
                candCopiedBytes += mainLen;

                foreach (string compSrc in cand.CompanionFiles)
                {
                    string compDst = Path.Combine(cueDir, Path.GetFileName(compSrc));
                    await CopySingleFileAtomicAsync(compSrc, compDst, (delta) =>
                    {
                        double pct = 100.0 * (completedBytes + delta) / totalBytes;
                        double itemPct = 85.0 * (candCopiedBytes + delta) / candTotalBytes;
                        double rawPct = 100.0 * (candCopiedBytes + delta) / candTotalBytes;
                        progress?.Report(new RomCopyProgress(i + 1, selectedCandidates.Count, Path.GetFileName(compSrc), Math.Clamp(pct, 0, 100),
                            $"Copying {Path.GetFileName(compSrc)} ({i + 1}/{selectedCandidates.Count})...",
                            ItemKey: candKey,
                            ItemPercent: Math.Clamp(itemPct, 0, 85),
                            ItemPhase: $"Copying {Math.Clamp(rawPct, 0, 100):0}%..."));
                    }, ct).ConfigureAwait(false);
                    long compLen = SafeFileLength(compSrc);
                    completedBytes += compLen;
                    candCopiedBytes += compLen;
                    destCompanions.Add(compDst);
                }
            }
            else
            {
                destMainPath = Path.Combine(consoleRomsDir, Path.GetFileName(cand.FullPath));
                await CopySingleFileAtomicAsync(cand.FullPath, destMainPath, (delta) =>
                {
                    double pct = 100.0 * (completedBytes + delta) / totalBytes;
                    double itemPct = 85.0 * (candCopiedBytes + delta) / candTotalBytes;
                    double rawPct = 100.0 * (candCopiedBytes + delta) / candTotalBytes;
                    progress?.Report(new RomCopyProgress(i + 1, selectedCandidates.Count, cand.FileName, Math.Clamp(pct, 0, 100),
                        $"Copying {cand.FileName} ({i + 1}/{selectedCandidates.Count})...",
                        ItemKey: candKey,
                        ItemPercent: Math.Clamp(itemPct, 0, 85),
                        ItemPhase: $"Copying {Math.Clamp(rawPct, 0, 100):0}%..."));
                }, ct).ConfigureAwait(false);
                long mainLen = SafeFileLength(cand.FullPath);
                completedBytes += mainLen;
                candCopiedBytes += mainLen;
            }

            string candFull = Path.GetFullPath(cand.FullPath);
            ConnectedRomEntry? existing = cfg.ConnectedRoms.FirstOrDefault(r =>
                string.Equals(NormalizePathKey(r.OriginalSourcePath), NormalizePathKey(candFull), StringComparison.OrdinalIgnoreCase)
                || string.Equals(NormalizePathKey(r.RomFilePath), NormalizePathKey(destMainPath), StringComparison.OrdinalIgnoreCase));

            var entry = existing ?? new ConnectedRomEntry();
            entry.Id = string.IsNullOrWhiteSpace(entry.Id) ? BuildProjectId(plat, Path.GetFileName(destMainPath)) : entry.Id;
            entry.RomName = uniqueStem;
            entry.Title = uniqueStem;
            entry.Platform = plat;
            entry.RomFilePath = Path.GetFullPath(destMainPath);
            entry.OriginalSourcePath = candFull;
            entry.SourceFolderPath = fullSource;
            entry.IsCopiedToGolem = true;
            entry.CompanionFiles = destCompanions;
            entry.SizeBytes = cand.SizeBytes;
            entry.SemanticDir = semDir;
            entry.PcPortDir = portDir;
            entry.AddedAtUtc ??= now;

            double postCopyOverall = Math.Clamp(100.0 * completedBytes / totalBytes, 0, 99);
            progress?.Report(new RomCopyProgress(
                i + 1,
                selectedCandidates.Count,
                cand.FileName,
                postCopyOverall,
                $"Estimating code size for {cand.RomName} ({i + 1}/{selectedCandidates.Count})...",
                ItemKey: candKey,
                ItemPercent: 88,
                ItemPhase: "Estimating code size..."));

            CodeSizeEstimate? est = await Task.Run(
                () => BinaryCodeEstimatorService.EstimateForRom(plat, entry.RomFilePath, entry.CompanionFiles),
                ct).ConfigureAwait(false);
            if (est is not null && est.EstimatedCodeBytes > 0)
            {
                entry.EstimatedCodeBytes = est.EstimatedCodeBytes;
                entry.EstimatedCodeSource = est.SourceLabel;
                entry.EstimatedCodeVersion = BinaryCodeEstimatorService.EstimatorVersion;
                entry.EstimatedSdkBytes = est.EstimatedSdkBytes;
                entry.EstimatedFunctionCount = est.EstimatedFunctionCount;
                entry.DetectedMiddleware = est.DetectedMiddleware is { Count: > 0 } ? est.DetectedMiddleware.ToList() : [];
            }

            if (existing is null) cfg.ConnectedRoms.Add(entry);
            copiedEntries.Add(entry);

            string donePhase = est is not null && est.EstimatedCodeBytes > 0
                ? $"Done · ~{ToolchainManagerService.FormatBytes(est.EstimatedCodeBytes)} code"
                : "Done";
            progress?.Report(new RomCopyProgress(
                i + 1,
                selectedCandidates.Count,
                cand.FileName,
                Math.Clamp(100.0 * completedBytes / totalBytes, 0, 100),
                $"Ready: {cand.RomName} ({i + 1}/{selectedCandidates.Count})",
                ItemKey: candKey,
                ItemPercent: 100,
                ItemPhase: donePhase,
                EstimatedCodeBytes: est?.EstimatedCodeBytes));
        }

        SaveConfig(cfg);
        progress?.Report(new RomCopyProgress(selectedCandidates.Count, selectedCandidates.Count, "", 100,
            $"Copied {copiedEntries.Count} ROM(s) into Golem."));
        return copiedEntries;
    }

    public async Task<int> BackfillMissingCodeSizeEstimatesAsync(CancellationToken ct = default)
    {
        GolemWorkspaceConfig cfg = LoadConfig();
        int updated = 0;

        foreach (ConnectedRomEntry rom in cfg.ConnectedRoms)
        {
            if (ct.IsCancellationRequested) break;
            string plat = NormalizePlatformId(rom.Platform) ?? PlatformIds.Ps2;

            if (plat == PlatformIds.Pc)
            {
                string semDirPc = !string.IsNullOrWhiteSpace(rom.SemanticDir)
                    ? rom.SemanticDir
                    : Path.Combine(SemanticRoot, SanitizeFolderName(rom.RomName));
                PcIntakeManifest? intake = PcGameDeployService.TryReadIntakeManifest(semDirPc);
                if (intake is not null && intake.EstimatedCodeBytes is > 0 && intake.EstimatedFunctionCount is > 0)
                {
                    if (rom.EstimatedCodeBytes <= 0 || rom.EstimatedCodeVersion < BinaryCodeEstimatorService.EstimatorVersion)
                    {
                        rom.EstimatedCodeBytes = intake.EstimatedCodeBytes.Value;
                        rom.EstimatedCodeSource = intake.EstimatedCodeSource ?? "PE .text (est. non-SDK)";
                        rom.EstimatedCodeVersion = BinaryCodeEstimatorService.EstimatorVersion;
                        rom.EstimatedSdkBytes = intake.EstimatedSdkBytes ?? 0;
                        rom.EstimatedFunctionCount = intake.EstimatedFunctionCount ?? 0;
                        rom.DetectedMiddleware = intake.DetectedMiddleware?.ToList() ?? [];
                        updated++;
                    }
                    continue;
                }
            }

            if ((rom.EstimatedCodeBytes > 0 && rom.EstimatedCodeVersion >= BinaryCodeEstimatorService.EstimatorVersion)
                || !IsRomEntryPresent(rom))
            {
                continue;
            }

            CodeSizeEstimate? est = await Task.Run(
                () => BinaryCodeEstimatorService.EstimateForRom(plat, rom.RomFilePath, rom.CompanionFiles),
                ct).ConfigureAwait(false);
            if (est is not null && est.EstimatedCodeBytes > 0)
            {
                rom.EstimatedCodeBytes = est.EstimatedCodeBytes;
                rom.EstimatedCodeSource = est.SourceLabel;
                rom.EstimatedCodeVersion = BinaryCodeEstimatorService.EstimatorVersion;
                rom.EstimatedSdkBytes = est.EstimatedSdkBytes;
                rom.EstimatedFunctionCount = est.EstimatedFunctionCount;
                rom.DetectedMiddleware = est.DetectedMiddleware is { Count: > 0 } ? est.DetectedMiddleware.ToList() : [];
                updated++;
            }
        }

        if (updated > 0)
        {
            SaveConfig(cfg);
        }
        return updated;
    }

    public bool RemoveConnectedRom(string romIdOrPath, bool deleteCopiedRomFile = false)
    {
        if (string.IsNullOrWhiteSpace(romIdOrPath)) return false;
        GolemWorkspaceConfig cfg = LoadConfig();
        ConnectedRomEntry? match = cfg.ConnectedRoms.FirstOrDefault(r =>
            string.Equals(r.Id, romIdOrPath, StringComparison.OrdinalIgnoreCase)
            || string.Equals(NormalizePathKey(r.RomFilePath), NormalizePathKey(romIdOrPath), StringComparison.OrdinalIgnoreCase));

        if (match is null) return false;

        if (deleteCopiedRomFile && match.IsCopiedToGolem)
        {
            string romsPrefix = NormalizePathKey(RomsRoot) + Path.DirectorySeparatorChar;
            string targetNorm = NormalizePathKey(match.RomFilePath);
            if (targetNorm.StartsWith(romsPrefix, StringComparison.OrdinalIgnoreCase))
            {
                try { if (File.Exists(match.RomFilePath)) File.Delete(match.RomFilePath); } catch { }
                foreach (string comp in match.CompanionFiles)
                {
                    if (NormalizePathKey(comp).StartsWith(romsPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        try { if (File.Exists(comp)) File.Delete(comp); } catch { }
                    }
                }
            }
        }

        cfg.ConnectedRoms.Remove(match);
        SaveConfig(cfg);
        return true;
    }

    public static bool IsRomEntryPresent(ConnectedRomEntry entry)
    {
        bool DirectExists()
        {
            if (string.IsNullOrWhiteSpace(entry.RomFilePath) || !File.Exists(entry.RomFilePath))
            {
                return false;
            }
            foreach (string comp in entry.CompanionFiles)
            {
                if (string.IsNullOrWhiteSpace(comp) || !File.Exists(comp))
                {
                    return false;
                }
            }
            return true;
        }

        if (DirectExists())
        {
            return true;
        }

        if (NormalizePlatformId(entry.Platform) == PlatformIds.Pc)
        {
            string? sourceDir = !string.IsNullOrWhiteSpace(entry.SourceFolderPath)
                ? entry.SourceFolderPath
                : Path.GetDirectoryName(entry.RomFilePath);
            string? vanillaDir = PcGameDeployService.ResolveEffectiveVanillaDir(sourceDir);
            if (!string.IsNullOrWhiteSpace(sourceDir)
                && !string.IsNullOrWhiteSpace(vanillaDir)
                && !string.Equals(NormalizePathKey(sourceDir), NormalizePathKey(vanillaDir), StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(vanillaDir))
            {
                bool ExistsInVanilla(string? filePath)
                {
                    if (string.IsNullOrWhiteSpace(filePath)) return false;
                    if (File.Exists(filePath)) return true;
                    try
                    {
                        string rel = Path.GetRelativePath(sourceDir, filePath);
                        if (rel.StartsWith("..", StringComparison.Ordinal)) return false;
                        return File.Exists(Path.Combine(vanillaDir, rel));
                    }
                    catch
                    {
                        return false;
                    }
                }

                if (ExistsInVanilla(entry.RomFilePath)
                    && entry.CompanionFiles.All(ExistsInVanilla))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public ConnectedRomEntry ReconnectRomFile(string romId, string newRomFilePath)
    {
        string full = Path.GetFullPath(newRomFilePath.Trim().Trim('"'));
        if (!File.Exists(full))
        {
            throw new FileNotFoundException("Selected ROM file does not exist.", full);
        }

        GolemWorkspaceConfig cfg = LoadConfig();
        ConnectedRomEntry entry = cfg.ConnectedRoms.FirstOrDefault(r =>
            string.Equals(r.Id, romId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Connected ROM '{romId}' was not found.");

        entry.RomFilePath = full;
        entry.OriginalSourcePath = full;
        entry.SourceFolderPath = Path.GetDirectoryName(full) ?? entry.SourceFolderPath;
        entry.IsCopiedToGolem = NormalizePathKey(full).StartsWith(NormalizePathKey(RomsRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        entry.SizeBytes = SafeFileLength(full);

        if (Path.GetExtension(full).Equals(".cue", StringComparison.OrdinalIgnoreCase))
        {
            entry.CompanionFiles = ParseCueCompanionFiles(full, Path.GetDirectoryName(full)!);
            entry.SizeBytes += entry.CompanionFiles.Sum(SafeFileLength);
        }
        else
        {
            entry.CompanionFiles = [];
        }

        SaveConfig(cfg);
        return entry;
    }

    public int ReconnectRomsFromFolder(string newFolderPath, string? targetRomId = null)
    {
        RomFolderScanResult scan = ScanRomsFolder(newFolderPath, recursive: true);
        RememberRomSourceFolder(scan.FolderPath);

        GolemWorkspaceConfig cfg = LoadConfig();
        int reconnected = 0;

        foreach (ConnectedRomEntry entry in cfg.ConnectedRoms)
        {
            if (!string.IsNullOrWhiteSpace(targetRomId)
                && !string.Equals(entry.Id, targetRomId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (string.IsNullOrWhiteSpace(targetRomId) && IsRomEntryPresent(entry))
            {
                continue;
            }

            string prevFileName = Path.GetFileName(entry.RomFilePath);
            DiscoveredRomCandidate? match = scan.Candidates.FirstOrDefault(c =>
                string.Equals(c.FileName, prevFileName, StringComparison.OrdinalIgnoreCase))
                ?? scan.Candidates.FirstOrDefault(c =>
                    string.Equals(c.RomName, entry.RomName, StringComparison.OrdinalIgnoreCase));

            if (match is null) continue;

            entry.RomFilePath = match.FullPath;
            entry.OriginalSourcePath = match.FullPath;
            entry.SourceFolderPath = scan.FolderPath;
            entry.IsCopiedToGolem = NormalizePathKey(match.FullPath).StartsWith(NormalizePathKey(RomsRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            entry.CompanionFiles = match.CompanionFiles.ToList();
            entry.SizeBytes = match.SizeBytes;
            reconnected++;
        }

        if (reconnected > 0)
        {
            SaveConfig(cfg);
        }
        return reconnected;
    }

    public (Dictionary<string, IReadOnlyList<GameCanvasSnapshot>> ByPlatform, List<ResolvedProjectRecord> AllRecords)
        ResolveAllProjects(string hubRoot, IReadOnlyList<IPlatformProvider> providers)
    {
        var providerMap = providers.ToDictionary(p => p.Id, p => p, StringComparer.OrdinalIgnoreCase);
        var byPlatformList = providers.ToDictionary(p => p.Id, _ => new List<GameCanvasSnapshot>(), StringComparer.OrdinalIgnoreCase);
        var records = new List<ResolvedProjectRecord>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var activeProjectCacheKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool projectCacheDirty = false;

        GolemWorkspaceConfig config = LoadConfigReadOnly();

        // 0. ROM-managed working environment entries (Golem/semantic/<RomName> & Golem/pc port/<RomName>)
        foreach (ConnectedRomEntry rom in config.ConnectedRoms)
        {
            string plat = NormalizePlatformId(rom.Platform) ?? PlatformIds.Ps2;
            if (!providerMap.TryGetValue(plat, out IPlatformProvider? provider)) continue;

            string semDir = !string.IsNullOrWhiteSpace(rom.SemanticDir)
                ? rom.SemanticDir
                : Path.Combine(SemanticRoot, SanitizeFolderName(rom.RomName));
            string portDir = !string.IsNullOrWhiteSpace(rom.PcPortDir)
                ? rom.PcPortDir
                : Path.Combine(PcPortRoot, SanitizeFolderName(rom.RomName));

            string semKey = NormalizePathKey(semDir);
            seenDirs.Add(semKey);

            bool romPresent = IsRomEntryPresent(rom);
            bool disconnected = !romPresent;

            var slots = new ProjectSlotMap
            {
                RetailMedia = rom.RomFilePath,
                Recomp = Path.Combine(semDir, "recomp"),
                Decomp = Path.Combine(semDir, "decomp"),
                Port = portDir,
                Progress = Path.Combine(semDir, "decomp", "docs", "progress", "summary.json")
            };

            string resolvedRomTitle = string.IsNullOrWhiteSpace(rom.Title) ? rom.RomName : rom.Title;
            GameCanvasSnapshot snap = Directory.Exists(semDir)
                ? ScanGameDirectoryCached(
                    provider,
                    resolvedRomTitle,
                    semDir,
                    slots,
                    activeProjectCacheKeys,
                    ref projectCacheDirty)
                : provider.ScanGameDirectory(resolvedRomTitle, semDir, slots);

            snap.GameDir = semDir;
            snap.DecompDir = Path.Combine(semDir, "decomp");
            snap.RecompDir = Path.Combine(semDir, "recomp");
            snap.IsRomDisconnected = disconnected;
            snap.IsRomCopied = rom.IsCopiedToGolem;
            snap.RomFilePath = rom.RomFilePath;
            snap.RomSourceFolder = rom.SourceFolderPath;
            snap.PcInstallDir = plat == PlatformIds.Pc ? rom.SourceFolderPath : null;
            if (plat == PlatformIds.Pc)
            {
                string? fallbackExe = null;
                if (!string.IsNullOrWhiteSpace(rom.RomFilePath)
                    && rom.RomFilePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    if (File.Exists(rom.RomFilePath))
                    {
                        fallbackExe = rom.RomFilePath;
                    }
                    else
                    {
                        string? sourceDir = !string.IsNullOrWhiteSpace(rom.SourceFolderPath)
                            ? rom.SourceFolderPath
                            : Path.GetDirectoryName(rom.RomFilePath);
                        string? vanillaDir = PcGameDeployService.ResolveEffectiveVanillaDir(sourceDir);
                        if (!string.IsNullOrWhiteSpace(sourceDir)
                            && !string.IsNullOrWhiteSpace(vanillaDir)
                            && Directory.Exists(vanillaDir))
                        {
                            try
                            {
                                string rel = Path.GetRelativePath(sourceDir, rom.RomFilePath);
                                if (!rel.StartsWith("..", StringComparison.Ordinal))
                                {
                                    string cand = Path.Combine(vanillaDir, rel);
                                    if (File.Exists(cand)) fallbackExe = cand;
                                }
                            }
                            catch { }
                        }
                    }
                }
                if (snap.PortReport is null)
                {
                    snap.PortReport = new PortBoilerplateReport
                    {
                        GameTitle = snap.Title,
                        PlatformLabel = "PC",
                        PortName = "Native PC",
                        PortDir = portDir,
                        ExePath = fallbackExe,
                        WiredCount = 0,
                        TotalCount = 2
                    };
                }
                else if (string.IsNullOrWhiteSpace(snap.PortReport.ExePath) && fallbackExe is not null)
                {
                    snap.PortReport.ExePath = fallbackExe;
                }
            }
            snap.SemanticDir = semDir;
            snap.PcPortDir = portDir;
            if (snap.TotalCodeBytes <= 0 && rom.EstimatedCodeBytes > 0)
            {
                snap.TotalCodeBytes = rom.EstimatedCodeBytes;
                snap.IsCodeSizeEstimated = true;
                snap.CodeSizeEstimateNote = rom.EstimatedCodeSource ?? "Binary scan estimate";
            }
            if (snap.Appraisal is null && rom.EstimatedCodeBytes > 0)
            {
                snap.Appraisal = new DecompAppraisalMetrics
                {
                    IsExamined = false,
                    GameCodeBytes = rom.EstimatedCodeBytes,
                    SdkCodeBytes = rom.EstimatedSdkBytes,
                    GameFunctions = rom.EstimatedFunctionCount,
                    MiddlewareTags = rom.DetectedMiddleware?.ToList() ?? []
                };
            }
            DecompPaceTrackerService.RecordSample(GolemRoot, snap);
            snap.ProjectSource = disconnected
                ? "Disconnected"
                : plat == PlatformIds.Pc
                    ? "Linked PC Game"
                    : (rom.IsCopiedToGolem ? "Copied ROM" : "Linked ROM");

            var slotStatus = new SlotStatusSummary
            {
                HasRetailMedia = romPresent || (plat == PlatformIds.Pc && File.Exists(Path.Combine(semDir, "intake", PcGameDeployService.IntakeManifestFileName))),
                HasRecomp = DirectoryHasAnyFile(slots.Recomp),
                HasDecomp = DirectoryHasAnyFile(Path.Combine(semDir, "decomp", "src"))
                    || DirectoryHasAnyFile(Path.Combine(semDir, "decompiled"))
                    || File.Exists(slots.Progress),
                HasPort = (plat == PlatformIds.Pc && (PcGameDeployService.ResolveDeployStageFiles(portDir).Files.Count > 0 || DirectoryHasAnyFile(Path.Combine(portDir, "src"))))
                    || DirectoryHasAnyFile(Path.Combine(portDir, "port"))
                    || DirectoryHasAnyFile(Path.Combine(portDir, "game"))
                    || DirectoryHasAnyFile(Path.Combine(portDir, "out")),
                HasProgress = File.Exists(slots.Progress),
                HasManifest = false
            };

            byPlatformList[provider.Id].Add(snap);
            records.Add(new ResolvedProjectRecord
            {
                Id = rom.Id,
                Title = snap.Title,
                Platform = plat,
                RootPath = semDir,
                Mode = "semantic",
                Source = snap.ProjectSource,
                IsRomManaged = true,
                IsRomCopied = rom.IsCopiedToGolem,
                IsRomDisconnected = disconnected,
                RomFilePath = rom.RomFilePath,
                RomSourceFolder = rom.SourceFolderPath,
                PcInstallDir = plat == PlatformIds.Pc ? rom.SourceFolderPath : null,
                SemanticDir = semDir,
                PcPortDir = portDir,
                WriteLocalManifest = false,
                Slots = slots,
                SlotStatus = slotStatus,
                Snapshot = snap
            });
        }

        void AddResolvedRecord(
            string title,
            string platformId,
            string rootPath,
            string mode,
            string source,
            bool writeLocalManifest,
            ProjectSlotMap slots,
            string? manifestPath)
        {
            if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath)) return;
            string key = NormalizePathKey(rootPath);
            if (!seenDirs.Add(key)) return;

            if (!providerMap.TryGetValue(platformId, out IPlatformProvider? provider))
            {
                return;
            }

            var resolvedSlots = new ProjectSlotMap
            {
                RetailMedia = ResolveSlotPath(rootPath, slots.RetailMedia),
                Recomp = ResolveSlotPath(rootPath, slots.Recomp),
                Decomp = ResolveSlotPath(rootPath, slots.Decomp),
                Port = ResolveSlotPath(rootPath, slots.Port),
                Progress = ResolveSlotPath(rootPath, slots.Progress)
            };

            GameCanvasSnapshot snap = ScanGameDirectoryCached(
                provider,
                title,
                rootPath,
                resolvedSlots,
                activeProjectCacheKeys,
                ref projectCacheDirty);
            snap.GameDir ??= rootPath;
            snap.ManifestPath = manifestPath;
            snap.ProjectSource = source;
            DecompPaceTrackerService.RecordSample(GolemRoot, snap);

            SlotStatusSummary status = EvaluateSlotStatus(rootPath, resolvedSlots, manifestPath);
            byPlatformList[provider.Id].Add(snap);
            records.Add(new ResolvedProjectRecord
            {
                Id = BuildProjectId(platformId, rootPath),
                Title = snap.Title,
                Platform = platformId,
                RootPath = rootPath,
                Mode = mode,
                Source = source,
                ManifestPath = manifestPath,
                WriteLocalManifest = writeLocalManifest,
                Slots = resolvedSlots,
                SlotStatus = status,
                Snapshot = snap
            });
        }

        // 1. Explicit connected projects (merging live golem.project.json if present)
        foreach (ConnectedProjectEntry conn in config.ConnectedProjects)
        {
            if (string.IsNullOrWhiteSpace(conn.RootPath) || !Directory.Exists(conn.RootPath)) continue;
            string fullRoot = Path.GetFullPath(conn.RootPath);

            GolemProjectManifest? liveManifest = TryReadManifest(fullRoot, out string? manifestPath);
            string title = !string.IsNullOrWhiteSpace(liveManifest?.Title) ? liveManifest.Title : conn.Title;
            string platform = NormalizePlatformId(liveManifest?.Platform)
                ?? NormalizePlatformId(conn.Platform)
                ?? PlatformIds.Ps2;
            string mode = !string.IsNullOrWhiteSpace(liveManifest?.Mode) ? liveManifest.Mode : conn.Mode;

            ProjectSlotMap mergedSlots = new()
            {
                RetailMedia = liveManifest?.Slots.RetailMedia ?? conn.Slots.RetailMedia,
                Recomp = liveManifest?.Slots.Recomp ?? conn.Slots.Recomp,
                Decomp = liveManifest?.Slots.Decomp ?? conn.Slots.Decomp,
                Port = liveManifest?.Slots.Port ?? conn.Slots.Port,
                Progress = liveManifest?.Slots.Progress ?? conn.Slots.Progress
            };

            AddResolvedRecord(
                title,
                platform,
                fullRoot,
                mode,
                "Connected",
                conn.WriteLocalManifest,
                mergedSlots,
                manifestPath);
        }

        // 2. Enabled Watched Roots
        foreach (WatchedRootEntry watched in config.WatchedRoots.Where(w => w.Enabled))
        {
            if (string.IsNullOrWhiteSpace(watched.Path) || !Directory.Exists(watched.Path)) continue;
            string watchedFull = Path.GetFullPath(watched.Path);

            // Tier 1: Manifest-anchored projects anywhere up to depth 3
            foreach (string projDir in FindManifestDirs(watchedFull, maxDepth: 3))
            {
                GolemProjectManifest? manifest = TryReadManifest(projDir, out string? manifestPath);
                if (manifest is null) continue;
                string plat = NormalizePlatformId(manifest.Platform) ?? PlatformIds.Ps2;
                string title = string.IsNullOrWhiteSpace(manifest.Title) ? Path.GetFileName(projDir) : manifest.Title;
                string mode = string.IsNullOrWhiteSpace(manifest.Mode) ? DefaultModeForPlatform(plat) : manifest.Mode;
                AddResolvedRecord(title, plat, projDir, mode, "Manifest", true, manifest.Slots, manifestPath);
            }

            // Tier 2: Platform convention folders inside watched root
            ScanConventionSubfoldersInWatchedRoot(watchedFull, AddResolvedRecord, seenDirs);

            // Tier 3: Direct child folders with clear auto-detected project markers
            try
            {
                foreach (string child in Directory.GetDirectories(watchedFull).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                {
                    string childName = Path.GetFileName(child);
                    if (SkipScanDirs.Contains(childName) || IsPlatformFolderName(childName)) continue;
                    if (seenDirs.Contains(NormalizePathKey(child))) continue;

                    FolderInspectionResult inspected = InspectFolder(child);
                    if (!string.Equals(inspected.PlatformConfidence, "unknown", StringComparison.OrdinalIgnoreCase))
                    {
                        AddResolvedRecord(
                            inspected.SuggestedTitle,
                            inspected.DetectedPlatform,
                            child,
                            inspected.SuggestedMode,
                            "Watched",
                            false,
                            inspected.DetectedSlots,
                            inspected.ExistingManifestPath);
                    }
                }
            }
            catch { }
        }

        // 3. Legacy Hub Root Auto-Discovery
        if (config.AutoDiscoverHubRoot && !string.IsNullOrWhiteSpace(hubRoot) && PlatformRegistry.IsDecompHubRoot(hubRoot))
        {
            foreach (IPlatformProvider provider in providers)
            {
                foreach (GameCanvasSnapshot snap in provider.ScanGames(hubRoot))
                {
                    string gameDir = snap.GameDir ?? "";
                    string key = string.IsNullOrWhiteSpace(gameDir)
                        ? $"virtual|{provider.Id}|{snap.Title}"
                        : NormalizePathKey(gameDir);

                    if (!seenDirs.Add(key)) continue;

                    string? manifestPath = null;
                    GolemProjectManifest? manifest = !string.IsNullOrWhiteSpace(gameDir)
                        ? TryReadManifest(gameDir, out manifestPath)
                        : null;

                    FolderInspectionResult? quick = !string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir)
                        ? InspectFolder(gameDir)
                        : null;

                    snap.ManifestPath ??= manifestPath;
                    snap.ProjectSource ??= manifest is not null ? "Manifest" : "Hub";

                    byPlatformList[provider.Id].Add(snap);
                    records.Add(new ResolvedProjectRecord
                    {
                        Id = BuildProjectId(provider.Id, string.IsNullOrWhiteSpace(gameDir) ? snap.Title : gameDir),
                        Title = snap.Title,
                        Platform = provider.Id,
                        RootPath = gameDir,
                        Mode = manifest?.Mode ?? quick?.SuggestedMode ?? DefaultModeForPlatform(provider.Id),
                        Source = manifest is not null ? "Manifest" : "Hub",
                        ManifestPath = manifestPath,
                        WriteLocalManifest = manifest is not null,
                        Slots = manifest?.Slots ?? quick?.DetectedSlots ?? new ProjectSlotMap(),
                        SlotStatus = quick?.SlotStatus ?? new SlotStatusSummary(),
                        Snapshot = snap
                    });
                }
            }
        }

        var finalByPlat = new Dictionary<string, IReadOnlyList<GameCanvasSnapshot>>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in byPlatformList)
        {
            finalByPlat[kv.Key] = kv.Value.OrderBy(g => g.Title, StringComparer.OrdinalIgnoreCase).ToList();
        }

        List<ResolvedProjectRecord> orderedRecords = records
            .OrderBy(r => r.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        PruneAndSaveProjectCache(activeProjectCacheKeys, projectCacheDirty);

        return (finalByPlat, orderedRecords);
    }

    public bool TryHydrateSnapshotUnits(GameCanvasSnapshot? snap)
    {
        if (snap is null || snap.Units.Count > 0 || string.IsNullOrWhiteSpace(snap.GameDir) || string.IsNullOrWhiteSpace(snap.PlatformId))
        {
            return false;
        }

        string key = BuildProjectCacheKey(snap.PlatformId, snap.GameDir);
        lock (_projectCacheLock)
        {
            Dictionary<string, ProjectScanCacheEntry> cache = EnsureProjectCacheLoadedUnsafe();
            if (cache.TryGetValue(key, out ProjectScanCacheEntry? hit) && hit.Snapshot?.Units.Count > 0)
            {
                snap.Units = hit.Snapshot.Units.ToList();
                return true;
            }
        }
        return false;
    }

    private static string BuildProjectCacheKey(string platformId, string rootDir)
        => $"{platformId.Trim().ToLowerInvariant()}|{NormalizePathKey(rootDir)}";

    private Dictionary<string, ProjectScanCacheEntry> EnsureProjectCacheLoadedUnsafe()
    {
        if (_projectScanCache is not null)
        {
            return _projectScanCache;
        }

        var loaded = new Dictionary<string, ProjectScanCacheEntry>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(ProjectCachePath))
            {
                string json = File.ReadAllText(ProjectCachePath, Encoding.UTF8);
                List<ProjectScanCacheEntry>? items = JsonSerializer.Deserialize<List<ProjectScanCacheEntry>>(json, CompactJsonOptions);
                if (items is not null)
                {
                    foreach (ProjectScanCacheEntry item in items)
                    {
                        if (item.CacheVersion == CurrentProjectCacheVersion && !string.IsNullOrWhiteSpace(item.Key) && item.Snapshot is not null)
                        {
                            loaded[item.Key] = item;
                        }
                    }
                }
            }
        }
        catch
        {
        }

        _projectScanCache = loaded;
        return _projectScanCache;
    }

    private GameCanvasSnapshot ScanGameDirectoryCached(
        IPlatformProvider provider,
        string title,
        string rootDir,
        ProjectSlotMap slots,
        HashSet<string> activeCacheKeys,
        ref bool cacheDirty)
    {
        string key = BuildProjectCacheKey(provider.Id, rootDir);
        activeCacheKeys.Add(key);
        string fingerprint = ComputeProjectFreshnessFingerprint(provider.Id, title, rootDir, slots);

        lock (_projectCacheLock)
        {
            Dictionary<string, ProjectScanCacheEntry> cache = EnsureProjectCacheLoadedUnsafe();
            if (cache.TryGetValue(key, out ProjectScanCacheEntry? hit)
                && string.Equals(hit.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                return CloneSnapshot(hit.Snapshot);
            }
        }

        GameCanvasSnapshot fresh = provider.ScanGameDirectory(title, rootDir, slots);
        GameCanvasSnapshot cachedCopy = CloneSnapshot(fresh);

        lock (_projectCacheLock)
        {
            Dictionary<string, ProjectScanCacheEntry> cache = EnsureProjectCacheLoadedUnsafe();
            cache[key] = new ProjectScanCacheEntry
            {
                CacheVersion = CurrentProjectCacheVersion,
                Key = key,
                Fingerprint = fingerprint,
                Snapshot = cachedCopy
            };
            cacheDirty = true;
        }

        return fresh;
    }

    private void PruneAndSaveProjectCache(HashSet<string> activeKeys, bool cacheDirty)
    {
        try
        {
            string? jsonToWrite = null;
            lock (_projectCacheLock)
            {
                Dictionary<string, ProjectScanCacheEntry> cache = EnsureProjectCacheLoadedUnsafe();
                List<string> stale = cache.Keys.Where(k => !activeKeys.Contains(k)).ToList();
                if (stale.Count > 0)
                {
                    foreach (string k in stale)
                    {
                        cache.Remove(k);
                    }
                    cacheDirty = true;
                }

                if (cacheDirty)
                {
                    jsonToWrite = JsonSerializer.Serialize(cache.Values.ToList(), CompactJsonOptions);
                }
            }

            if (jsonToWrite is not null)
            {
                string? dir = Path.GetDirectoryName(ProjectCachePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                string tmp = ProjectCachePath + ".tmp";
                File.WriteAllText(tmp, jsonToWrite, Encoding.UTF8);
                File.Move(tmp, ProjectCachePath, overwrite: true);
            }
        }
        catch
        {
        }
    }

    private static string ComputeProjectFreshnessFingerprint(
        string platformId,
        string title,
        string rootDir,
        ProjectSlotMap slots)
    {
        var sb = new StringBuilder(512);
        sb.Append(platformId).Append('|').Append(title).Append('|').Append(NormalizePathKey(rootDir))
            .Append("|audit=").Append(PortBoilerplateAuditor.N64StandardCapabilityCount)
            .Append('/').Append(PortBoilerplateAuditor.Ps2StandardCapabilityCount)
            .Append('/').Append(PortBoilerplateAuditor.Ps1StandardCapabilityCount);

        static void AppendDirStamp(StringBuilder builder, string label, string? dir)
        {
            builder.Append('|').Append(label).Append(':');
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                builder.Append('0');
                return;
            }
            try
            {
                builder.Append(Directory.GetLastWriteTimeUtc(dir).Ticks);
            }
            catch
            {
                builder.Append('x');
            }
        }

        static void AppendFileStamp(StringBuilder builder, string label, string? file)
        {
            builder.Append('|').Append(label).Append(':');
            if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
            {
                builder.Append('0');
                return;
            }
            try
            {
                var fi = new FileInfo(file);
                builder.Append(fi.LastWriteTimeUtc.Ticks).Append(':').Append(fi.Length);
            }
            catch
            {
                builder.Append('x');
            }
        }

        string decompDir = !string.IsNullOrWhiteSpace(slots.Decomp) ? slots.Decomp : Path.Combine(rootDir, "decomp");
        string decompiledDir = Path.Combine(rootDir, "decompiled");
        string recompDir = !string.IsNullOrWhiteSpace(slots.Recomp) ? slots.Recomp : Path.Combine(rootDir, "recomp");
        string portDir = !string.IsNullOrWhiteSpace(slots.Port) ? slots.Port : Path.Combine(rootDir, "port");

        AppendDirStamp(sb, "root", rootDir);
        AppendDirStamp(sb, "decomp", decompDir);
        AppendDirStamp(sb, "decomp_src", Path.Combine(decompDir, "src"));
        AppendDirStamp(sb, "decomp_inc", Path.Combine(decompDir, "include"));
        AppendDirStamp(sb, "decomp_asm", Path.Combine(decompDir, "asm"));
        AppendDirStamp(sb, "decomp_cfg", Path.Combine(decompDir, "config"));
        AppendDirStamp(sb, "decomp_docs", Path.Combine(decompDir, "docs"));
        AppendDirStamp(sb, "decomp_prog", Path.Combine(decompDir, "docs", "progress"));
        AppendDirStamp(sb, "decomp_ghidra", Path.Combine(decompDir, "ghidra_dump"));
        AppendDirStamp(sb, "decomp_ghidra_macro", Path.Combine(decompDir, "ghidra_dump", "macro"));

        AppendDirStamp(sb, "decompiled", decompiledDir);
        AppendDirStamp(sb, "decompiled_src", Path.Combine(decompiledDir, "src"));
        AppendDirStamp(sb, "decompiled_prog", Path.Combine(decompiledDir, "docs", "progress"));

        AppendDirStamp(sb, "recomp", recompDir);
        AppendDirStamp(sb, "recomp_src", Path.Combine(recompDir, "src"));

        AppendDirStamp(sb, "port", portDir);
        AppendDirStamp(sb, "port_src", Path.Combine(portDir, "src"));
        AppendDirStamp(sb, "port_out", Path.Combine(portDir, "out"));
        AppendDirStamp(sb, "port_mods", Path.Combine(portDir, "mods"));
        AppendDirStamp(sb, "port_sub", Path.Combine(portDir, "port"));
        AppendDirStamp(sb, "port_game", Path.Combine(portDir, "game"));
        AppendDirStamp(sb, "intake", Path.Combine(rootDir, "intake"));

        AppendFileStamp(sb, "slot_prog", slots.Progress);
        AppendFileStamp(sb, "slot_media", slots.RetailMedia);
        AppendFileStamp(sb, "summary", Path.Combine(decompDir, "docs", "progress", "summary.json"));
        AppendFileStamp(sb, "summary_alt", Path.Combine(decompiledDir, "docs", "progress", "summary.json"));
        AppendFileStamp(sb, "verify_prog", Path.Combine(decompDir, "docs", "progress", "verify_report.json"));
        AppendFileStamp(sb, "verify_docs", Path.Combine(decompDir, "docs", "verify_report.json"));
        AppendFileStamp(sb, "inspect", Path.Combine(decompDir, "docs", "inspect.json"));
        AppendFileStamp(sb, "elf_sum", Path.Combine(decompDir, "docs", "elf_summary.json"));
        AppendFileStamp(sb, "sym_addrs", Path.Combine(decompDir, "config", "symbol_addrs.txt"));
        AppendFileStamp(sb, "syms_json", Path.Combine(decompDir, "config", "symbols.json"));
        AppendFileStamp(sb, "rosetta", Path.Combine(decompDir, "rosetta_pe_telemetry.json"));
        AppendFileStamp(sb, "tu_rep", Path.Combine(decompDir, "readability_and_tu_report.json"));
        AppendFileStamp(sb, "obs_tel", Path.Combine(decompDir, "ghidra_dump", "macro", "observer_telemetry.json"));
        AppendFileStamp(sb, "mod_ready", Path.Combine(decompDir, "ghidra_dump", "macro", "mod_readiness.json"));
        AppendFileStamp(sb, "pc_intake", Path.Combine(rootDir, "intake", PcGameDeployService.IntakeManifestFileName));
        AppendFileStamp(sb, "port_settings", Path.Combine(portDir, "settings.json"));
        AppendFileStamp(sb, "port_cmake", Path.Combine(portDir, "CMakeLists.txt"));
        AppendFileStamp(sb, "port_mods_json", Path.Combine(portDir, "mods", "mods.json"));

        string portOutDir = Path.Combine(portDir, "out");
        if (Directory.Exists(portOutDir))
        {
            try
            {
                foreach (string exe in Directory.EnumerateFiles(portOutDir, "*.exe").OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                {
                    AppendFileStamp(sb, "exe_" + Path.GetFileName(exe), exe);
                }
            }
            catch { }
        }

        return sb.ToString();
    }

    private static GameCanvasSnapshot CloneSnapshot(GameCanvasSnapshot src) => new()
    {
        PlatformId = src.PlatformId,
        Title = src.Title,
        Subtitle = src.Subtitle,
        TotalCodeBytes = src.TotalCodeBytes,
        IsCodeSizeEstimated = src.IsCodeSizeEstimated,
        CodeSizeEstimateNote = src.CodeSizeEstimateNote,
        Appraisal = src.Appraisal?.Clone(),
        StatusBadge = src.StatusBadge,
        StatusAccentHex = src.StatusAccentHex,
        DataSourceNote = src.DataSourceNote,
        GameDir = src.GameDir,
        DecompDir = src.DecompDir,
        RecompDir = src.RecompDir,
        ManifestPath = src.ManifestPath,
        ProjectSource = src.ProjectSource,
        IsRomDisconnected = src.IsRomDisconnected,
        IsRomCopied = src.IsRomCopied,
        RomFilePath = src.RomFilePath,
        RomSourceFolder = src.RomSourceFolder,
        PcInstallDir = src.PcInstallDir,
        SemanticDir = src.SemanticDir,
        PcPortDir = src.PcPortDir,
        ActionTag = src.ActionTag,
        ActionLabel = src.ActionLabel,
        DropdownPctLabel = src.DropdownPctLabel,
        DropdownPctHex = src.DropdownPctHex,
        PrimaryPctLabel = src.PrimaryPctLabel,
        PrimaryPctHex = src.PrimaryPctHex,
        SecondaryPctLabel = src.SecondaryPctLabel,
        SecondaryPctHex = src.SecondaryPctHex,
        PortReport = src.PortReport is null
            ? null
            : new PortBoilerplateReport
            {
                GameTitle = src.PortReport.GameTitle,
                PlatformLabel = src.PortReport.PlatformLabel,
                PortName = src.PortReport.PortName,
                PortDir = src.PortReport.PortDir,
                SettingsJsonPath = src.PortReport.SettingsJsonPath,
                MemcardDir = src.PortReport.MemcardDir,
                PortLogPath = src.PortReport.PortLogPath,
                ExePath = src.PortReport.ExePath,
                VanillaExePath = src.PortReport.VanillaExePath,
                ModsManifestPath = src.PortReport.ModsManifestPath,
                GameplayModCount = src.PortReport.GameplayModCount,
                GameplayModNames = src.PortReport.GameplayModNames.ToList(),
                LaunchArgs = src.PortReport.LaunchArgs,
                WiredCount = src.PortReport.WiredCount,
                TotalCount = src.PortReport.TotalCount,
                Capabilities = src.PortReport.Capabilities.ToList()
            },
        PlatformStrip = src.PlatformStrip.ToList(),
        PipelineSteps = src.PipelineSteps.ToList(),
        HeroCards = src.HeroCards.ToList(),
        Categories = src.Categories.ToList(),
        ReadabilityRows = src.ReadabilityRows.ToList(),
        DebtPills = src.DebtPills.ToList(),
        Units = src.Units.ToList()
    };

    private static readonly HashSet<string> ReferenceSourceExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".c", ".cpp", ".cc", ".h", ".hpp", ".s", ".asm", ".py", ".rs"
    };

    private static readonly HashSet<string> ReferenceSkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "build", "out", "bin", "obj", "__pycache__", ".vs", ".idea"
    };

    /// <summary>
    /// Links an external vanilla decomp or PC port folder into the Reference Library as read-only.
    /// </summary>
    public ReferenceLibraryLinkEntry AddReferenceFolder(string folderPath, string? label = null)
    {
        string full = NormalizePathKey(folderPath);
        if (!Directory.Exists(full))
        {
            throw new DirectoryNotFoundException($"Reference folder not found: {full}");
        }

        GolemWorkspaceConfig config = LoadConfig();
        ReferenceLibraryLinkEntry? existing = config.ReferenceFolders
            .FirstOrDefault(r => string.Equals(NormalizePathKey(r.Path), full, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            return existing;
        }

        string resolvedLabel = string.IsNullOrWhiteSpace(label)
            ? Path.GetFileName(full)
            : label.Trim();
        var entry = new ReferenceLibraryLinkEntry
        {
            Path = full,
            Label = string.IsNullOrWhiteSpace(resolvedLabel) ? full : resolvedLabel,
            AddedAtUtc = DateTime.UtcNow.ToString("O")
        };
        config.ReferenceFolders.Add(entry);
        SaveConfig(config);
        return entry;
    }

    /// <summary>
    /// Unlinks an externally linked Reference Library folder without modifying files on disk.
    /// </summary>
    public bool RemoveReferenceFolder(string folderPath)
    {
        string key = NormalizePathKey(folderPath);
        GolemWorkspaceConfig config = LoadConfig();
        int removed = config.ReferenceFolders.RemoveAll(r =>
            string.Equals(NormalizePathKey(r.Path), key, StringComparison.OrdinalIgnoreCase));
        if (removed > 0)
        {
            SaveConfig(config);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Scans `reference_library/` and externally linked reference folders for read-only vanilla references.
    /// </summary>
    public List<ReferenceLibraryEntry> ScanReferenceLibrary()
    {
        var entries = new List<ReferenceLibraryEntry>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool cacheDirty = false;

        if (Directory.Exists(ReferenceLibraryRoot))
        {
            try
            {
                foreach (string dir in Directory.GetDirectories(ReferenceLibraryRoot).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                {
                    string name = Path.GetFileName(dir);
                    if (name.StartsWith(".", StringComparison.Ordinal)) continue;

                    string? containerHint = name.ToLowerInvariant() switch
                    {
                        "decomps" or "decomp" => "decomp",
                        "pc_ports" or "pc ports" or "pcports" or "ports" => "pc_port",
                        _ => null
                    };

                    if (containerHint is not null)
                    {
                        foreach (string sub in Directory.GetDirectories(dir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                        {
                            if (Path.GetFileName(sub).StartsWith(".", StringComparison.Ordinal)) continue;
                            string subKey = NormalizePathKey(sub);
                            if (seenPaths.Add(subKey))
                            {
                                entries.Add(InspectReferenceFolderCached(sub, null, containerHint, null, isLinkedExternal: false, ref cacheDirty));
                            }
                        }
                        continue;
                    }

                    string key = NormalizePathKey(dir);
                    if (seenPaths.Add(key))
                    {
                        entries.Add(InspectReferenceFolderCached(dir, null, null, null, isLinkedExternal: false, ref cacheDirty));
                    }
                }
            }
            catch { }
        }

        GolemWorkspaceConfig config = LoadConfigReadOnly();
        foreach (ReferenceLibraryLinkEntry link in config.ReferenceFolders)
        {
            if (string.IsNullOrWhiteSpace(link.Path)) continue;
            string key = NormalizePathKey(link.Path);
            if (!seenPaths.Add(key)) continue;

            entries.Add(InspectReferenceFolderCached(
                key,
                string.IsNullOrWhiteSpace(link.Label) ? null : link.Label,
                string.IsNullOrWhiteSpace(link.Category) ? null : link.Category,
                string.IsNullOrWhiteSpace(link.Platform) ? null : link.Platform,
                isLinkedExternal: true,
                ref cacheDirty));
        }

        PruneAndSaveReferenceCache(seenPaths, cacheDirty);

        return entries.OrderBy(e => e.Title, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private Dictionary<string, ReferenceScanCacheEntry> EnsureReferenceCacheLoadedUnsafe()
    {
        if (_referenceScanCache is not null)
        {
            return _referenceScanCache;
        }

        var loaded = new Dictionary<string, ReferenceScanCacheEntry>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(ReferenceCachePath))
            {
                string json = File.ReadAllText(ReferenceCachePath, Encoding.UTF8);
                List<ReferenceScanCacheEntry>? items = JsonSerializer.Deserialize<List<ReferenceScanCacheEntry>>(json, CompactJsonOptions);
                if (items is not null)
                {
                    foreach (ReferenceScanCacheEntry item in items)
                    {
                        if (!string.IsNullOrWhiteSpace(item.Path) && item.Entry is not null)
                        {
                            loaded[NormalizePathKey(item.Path)] = item;
                        }
                    }
                }
            }
        }
        catch
        {
        }

        _referenceScanCache = loaded;
        return _referenceScanCache;
    }

    private ReferenceLibraryEntry InspectReferenceFolderCached(
        string folderPath,
        string? labelOverride,
        string? categoryHint,
        string? platformOverride,
        bool isLinkedExternal,
        ref bool cacheDirty)
    {
        if (!Directory.Exists(folderPath))
        {
            return InspectReferenceFolder(folderPath, labelOverride, categoryHint, platformOverride, isLinkedExternal);
        }

        string key = NormalizePathKey(folderPath);
        long writeTicks = 0;
        int topCount = -1;
        try
        {
            writeTicks = Directory.GetLastWriteTimeUtc(folderPath).Ticks;
            topCount = Directory.EnumerateFileSystemEntries(folderPath).Count();
        }
        catch { }

        lock (_referenceCacheLock)
        {
            Dictionary<string, ReferenceScanCacheEntry> cache = EnsureReferenceCacheLoadedUnsafe();
            if (writeTicks != 0
                && topCount >= 0
                && cache.TryGetValue(key, out ReferenceScanCacheEntry? hit)
                && hit.RootWriteUtcTicks == writeTicks
                && hit.TopEntryCount == topCount
                && !hit.Entry.IsMissing
                && string.Equals(hit.LabelOverride, labelOverride, StringComparison.Ordinal)
                && string.Equals(hit.CategoryHint, categoryHint, StringComparison.Ordinal)
                && string.Equals(hit.PlatformOverride, platformOverride, StringComparison.Ordinal)
                && hit.IsLinkedExternal == isLinkedExternal)
            {
                return new ReferenceLibraryEntry
                {
                    Title = hit.Entry.Title,
                    RawFolderName = hit.Entry.RawFolderName,
                    Platform = hit.Entry.Platform,
                    Category = hit.Entry.Category,
                    MaterialType = hit.Entry.MaterialType,
                    Path = hit.Entry.Path,
                    UpstreamUrl = hit.Entry.UpstreamUrl,
                    Summary = hit.Entry.Summary,
                    SourceFileCount = hit.Entry.SourceFileCount,
                    SizeBytes = hit.Entry.SizeBytes,
                    IsLinkedExternal = hit.Entry.IsLinkedExternal,
                    IsMissing = hit.Entry.IsMissing,
                    ReadOnlyVanilla = hit.Entry.ReadOnlyVanilla
                };
            }
        }

        ReferenceLibraryEntry inspected = InspectReferenceFolder(folderPath, labelOverride, categoryHint, platformOverride, isLinkedExternal);
        if (!inspected.IsMissing)
        {
            lock (_referenceCacheLock)
            {
                Dictionary<string, ReferenceScanCacheEntry> cache = EnsureReferenceCacheLoadedUnsafe();
                cache[key] = new ReferenceScanCacheEntry
                {
                    Path = key,
                    RootWriteUtcTicks = writeTicks,
                    TopEntryCount = topCount,
                    LabelOverride = labelOverride,
                    CategoryHint = categoryHint,
                    PlatformOverride = platformOverride,
                    IsLinkedExternal = isLinkedExternal,
                    Entry = inspected
                };
                cacheDirty = true;
            }
        }

        return inspected;
    }

    private void PruneAndSaveReferenceCache(HashSet<string> activeKeys, bool cacheDirty)
    {
        try
        {
            string? jsonToWrite = null;
            lock (_referenceCacheLock)
            {
                Dictionary<string, ReferenceScanCacheEntry> cache = EnsureReferenceCacheLoadedUnsafe();
                List<string> stale = cache.Keys.Where(k => !activeKeys.Contains(k)).ToList();
                if (stale.Count > 0)
                {
                    foreach (string k in stale)
                    {
                        cache.Remove(k);
                    }
                    cacheDirty = true;
                }

                if (cacheDirty)
                {
                    jsonToWrite = JsonSerializer.Serialize(cache.Values.ToList(), CompactJsonOptions);
                }
            }

            if (jsonToWrite is not null)
            {
                string? dir = Path.GetDirectoryName(ReferenceCachePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                string tmp = ReferenceCachePath + ".tmp";
                File.WriteAllText(tmp, jsonToWrite, Encoding.UTF8);
                File.Move(tmp, ReferenceCachePath, overwrite: true);
            }
        }
        catch
        {
        }
    }

    private static readonly Regex RepoSlugParenSuffixRegex = new(
        @"\s*\([a-z0-9._-]+-(?:decomp|recomp|port|pc-port|pcport)\)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string CleanReferenceDisplayTitle(string rawFolderName)
    {
        string trimmed = (rawFolderName ?? "").Trim();
        if (string.IsNullOrWhiteSpace(trimmed)) return trimmed;
        string cleaned = RepoSlugParenSuffixRegex.Replace(trimmed, "").Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? trimmed : cleaned;
    }

    public static ReferenceLibraryEntry InspectReferenceFolder(
        string folderPath,
        string? labelOverride = null,
        string? categoryHint = null,
        string? platformOverride = null,
        bool isLinkedExternal = false)
    {
        string rawFolderName = Path.GetFileName(folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(rawFolderName)) rawFolderName = folderPath;

        string title = !string.IsNullOrWhiteSpace(labelOverride)
            ? labelOverride.Trim()
            : CleanReferenceDisplayTitle(rawFolderName);
        if (string.IsNullOrWhiteSpace(title)) title = rawFolderName;

        if (!Directory.Exists(folderPath))
        {
            return new ReferenceLibraryEntry
            {
                Title = title,
                RawFolderName = rawFolderName,
                Platform = NormalizeReferencePlatform(platformOverride) ?? "multi",
                Category = NormalizeReferenceCategory(categoryHint) ?? "decomp",
                MaterialType = "Folder not found",
                Path = folderPath,
                Summary = "Linked folder not found on disk",
                IsLinkedExternal = isLinkedExternal,
                IsMissing = true,
                ReadOnlyVanilla = true
            };
        }

        string? upstreamUrl = TryReadGitOriginUrl(folderPath);
        (string readmeSummary, string readmeWindow) = TryReadReadmeSummaryAndWindow(folderPath);
        (int srcCount, long sizeBytes) = MeasureReferenceFolder(folderPath);

        string category = NormalizeReferenceCategory(categoryHint) ?? DetectReferenceCategory(folderPath, rawFolderName, title, upstreamUrl, readmeSummary);
        string platform = NormalizeReferencePlatform(platformOverride) ?? DetectReferencePlatform(folderPath, title, upstreamUrl, readmeSummary);
        string materialType = DetectReferenceMaterialType(folderPath, category, rawFolderName, upstreamUrl, readmeWindow);

        string summary = !string.IsNullOrWhiteSpace(readmeSummary)
            ? readmeSummary
            : (FormatUpstreamDisplay(upstreamUrl) ?? $"Vanilla {category.Replace('_', ' ')} reference ({srcCount:N0} source files)");

        return new ReferenceLibraryEntry
        {
            Title = title,
            RawFolderName = rawFolderName,
            Platform = platform,
            Category = category,
            MaterialType = materialType,
            Path = folderPath,
            UpstreamUrl = upstreamUrl,
            Summary = summary,
            SourceFileCount = srcCount,
            SizeBytes = sizeBytes,
            IsLinkedExternal = isLinkedExternal,
            IsMissing = false,
            ReadOnlyVanilla = true
        };
    }

    private static string DetectReferenceMaterialType(string root, string category, string rawFolderName, string? upstreamUrl, string readmeWindow)
    {
        string lowerReadme = (readmeWindow ?? "").ToLowerInvariant();
        bool isSemantic = File.Exists(Path.Combine(root, "semantic_overrides.json"))
            || (Directory.Exists(Path.Combine(root, "decomp")) && Directory.Exists(Path.Combine(root, "recomp")))
            || lowerReadme.Contains("semantic decompilation", StringComparison.Ordinal);

        string summaryJson = Path.Combine(root, "docs", "progress", "summary.json");
        bool summaryHasMatching = false;
        if (File.Exists(summaryJson))
        {
            try
            {
                string head = ReadFileHead(summaryJson, 4096);
                if (head.Contains("\"mode\": \"semantic\"", StringComparison.OrdinalIgnoreCase)
                    || head.Contains("\"mode\":\"semantic\"", StringComparison.OrdinalIgnoreCase))
                {
                    isSemantic = true;
                }
                else if (head.Contains("\"matched_code\"", StringComparison.OrdinalIgnoreCase)
                         || head.Contains("\"matched_functions\"", StringComparison.OrdinalIgnoreCase))
                {
                    summaryHasMatching = true;
                }
            }
            catch { }
        }

        bool isByteMatching = !isSemantic && (
            lowerReadme.Contains("matching decompilation", StringComparison.Ordinal)
            || lowerReadme.Contains("byte for byte", StringComparison.Ordinal)
            || lowerReadme.Contains("byte-for-byte", StringComparison.Ordinal)
            || lowerReadme.Contains("identical to the disc", StringComparison.Ordinal)
            || lowerReadme.Contains("identical to the original", StringComparison.Ordinal)
            || lowerReadme.Contains("compiled code has been matched", StringComparison.Ordinal)
            || lowerReadme.Contains("decomp.dev/", StringComparison.Ordinal)
            || lowerReadme.Contains("decomp.me/", StringComparison.Ordinal)
            || lowerReadme.Contains("sha-1 matches", StringComparison.Ordinal)
            || lowerReadme.Contains("sha1 matches", StringComparison.Ordinal)
            || lowerReadme.Contains("100% matching", StringComparison.Ordinal)
            || Directory.Exists(Path.Combine(root, "src", "nonmatching"))
            || Directory.Exists(Path.Combine(root, "nonmatching"))
            || File.Exists(Path.Combine(root, "objdiff.json"))
            || File.Exists(Path.Combine(root, "permute.sh"))
            || File.Exists(Path.Combine(root, "permute_defaults.toml"))
            || File.Exists(Path.Combine(root, "tools", "match.py"))
            || File.Exists(Path.Combine(root, "tools", "objcmp.py"))
            || File.Exists(Path.Combine(root, "config", "sha1sums.txt"))
            || File.Exists(Path.Combine(root, "docs", "pal", "progress.json"))
            || summaryHasMatching);

        bool isLeakedSource = false;
        bool isOpenSourceEngine = false;
        if (category == "decomp" && !isSemantic && !isByteMatching)
        {
            string metaLower = $"{rawFolderName} {upstreamUrl}".ToLowerInvariant();
            bool hasDecompMarkers = metaLower.Contains("decomp", StringComparison.Ordinal)
                || Directory.Exists(Path.Combine(root, "asm"))
                || File.Exists(Path.Combine(root, "config", "symbol_addrs.txt"));

            if (!hasDecompMarkers)
            {
                bool hasTopSln = false;
                try { hasTopSln = Directory.EnumerateFiles(root, "*.sln", SearchOption.TopDirectoryOnly).Any(); }
                catch { }

                isLeakedSource = File.Exists(Path.Combine(root, "MSSCCPRJ.SCC"))
                    || metaLower.Contains("source-full", StringComparison.Ordinal)
                    || metaLower.Contains("source_full", StringComparison.Ordinal)
                    || metaLower.Contains("leaked", StringComparison.Ordinal)
                    || lowerReadme.Contains("leaked source", StringComparison.Ordinal)
                    || (lowerReadme.Contains("source sdk", StringComparison.Ordinal) && hasTopSln);

                if (!isLeakedSource)
                {
                    isOpenSourceEngine = lowerReadme.Contains("drop-in replacement for original engine", StringComparison.Ordinal)
                        || lowerReadme.Contains("improved version of the", StringComparison.Ordinal)
                        || lowerReadme.Contains("open-source engine", StringComparison.Ordinal)
                        || lowerReadme.Contains("open source engine", StringComparison.Ordinal);
                }
            }
        }

        return category switch
        {
            "pc_port" => "Native PC port",
            "mixed" => isByteMatching ? "Byte-matching decompilation & PC port"
                     : isSemantic ? "Semantic decompilation & PC port"
                     : "Decompilation & PC port",
            "decomp" => isByteMatching ? "Byte-matching decompilation"
                     : isSemantic ? "Semantic decompilation"
                     : isLeakedSource ? "Leaked source code"
                     : isOpenSourceEngine ? "Open-source engine"
                     : "Decompilation",
            _ => "Reference codebase"
        };
    }

    private static string ReadFileHead(string path, int maxChars)
    {
        using var sr = new StreamReader(path);
        char[] buf = new char[maxChars];
        int read = sr.ReadBlock(buf, 0, maxChars);
        return read > 0 ? new string(buf, 0, read) : "";
    }

    private static string? TryReadGitOriginUrl(string root)
    {
        string gitCfg = Path.Combine(root, ".git", "config");
        if (!File.Exists(gitCfg)) return null;
        try
        {
            bool inOrigin = false;
            foreach (string raw in File.ReadLines(gitCfg))
            {
                string line = raw.Trim();
                if (line.StartsWith("[", StringComparison.Ordinal))
                {
                    inOrigin = line.Equals("[remote \"origin\"]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }
                if (inOrigin && line.StartsWith("url", StringComparison.OrdinalIgnoreCase))
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0)
                    {
                        return line[(eq + 1)..].Trim();
                    }
                }
            }
        }
        catch { }
        return null;
    }

    private static (string Summary, string Window) TryReadReadmeSummaryAndWindow(string root)
    {
        foreach (string name in new[] { "README.md", "readme.md", "README.txt", "README" })
        {
            string path = Path.Combine(root, name);
            if (!File.Exists(path)) continue;
            try
            {
                var windowSb = new StringBuilder();
                string summary = "";
                foreach (string raw in File.ReadLines(path).Take(120))
                {
                    if (windowSb.Length < 8192)
                    {
                        windowSb.AppendLine(raw);
                    }
                    if (!string.IsNullOrWhiteSpace(summary)) continue;

                    string t = raw.Trim();
                    if (string.IsNullOrWhiteSpace(t)) continue;
                    if (t.StartsWith("#", StringComparison.Ordinal)
                        || t.StartsWith("![", StringComparison.Ordinal)
                        || t.StartsWith("[![", StringComparison.Ordinal)
                        || t.StartsWith("<", StringComparison.Ordinal)
                        || t.StartsWith("---", StringComparison.Ordinal)
                        || t.StartsWith("```", StringComparison.Ordinal)
                        || t.StartsWith(">", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    string clean = Regex.Replace(t, @"\[([^\]]+)\]\([^)]+\)", "$1");
                    clean = clean.Replace("`", "").Replace("**", "").Trim();
                    if (clean.Length > 140) clean = clean[..137].TrimEnd() + "...";
                    if (!string.IsNullOrWhiteSpace(clean)) summary = clean;
                }
                return (summary, windowSb.ToString());
            }
            catch { }
        }
        return ("", "");
    }

    private static (int SourceFiles, long SizeBytes) MeasureReferenceFolder(string root)
    {
        int srcFiles = 0;
        long totalBytes = 0;
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            try
            {
                foreach (string f in Directory.EnumerateFiles(dir))
                {
                    try
                    {
                        totalBytes += new FileInfo(f).Length;
                        if (ReferenceSourceExts.Contains(Path.GetExtension(f)))
                        {
                            srcFiles++;
                        }
                    }
                    catch { }
                }
                foreach (string sub in Directory.EnumerateDirectories(dir))
                {
                    string name = Path.GetFileName(sub);
                    if (!ReferenceSkipDirs.Contains(name))
                    {
                        stack.Push(sub);
                    }
                }
            }
            catch { }
        }
        return (srcFiles, totalBytes);
    }

    private static string? NormalizeReferenceCategory(string? raw)
        => (raw ?? "").Trim().ToLowerInvariant() switch
        {
            "decomp" or "decomps" => "decomp",
            "pc_port" or "pcport" or "pc_ports" or "port" or "ports" or "mixed" => "pc_port",
            "reference" or "other" => "reference",
            _ => null
        };

    private static string? NormalizeReferencePlatform(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (raw.Trim().Equals("multi", StringComparison.OrdinalIgnoreCase)) return "multi";
        return NormalizePlatformId(raw);
    }

    private static string DetectReferenceCategory(string root, string rawFolderName, string title, string? upstreamUrl, string readmeSummary)
    {
        bool hasPortDirs = Directory.Exists(Path.Combine(root, "pc_port"))
            || Directory.Exists(Path.Combine(root, "pcport"))
            || Directory.Exists(Path.Combine(root, "port"))
            || Directory.Exists(Path.Combine(root, "native_port"))
            || Directory.Exists(Path.Combine(root, "patches"))
            || Directory.Exists(Path.Combine(root, "third_party", "rt64"))
            || (File.Exists(Path.Combine(root, "CMakeLists.txt")) && (
                Directory.Exists(Path.Combine(root, "renderer"))
                || Directory.Exists(Path.Combine(root, "hal"))
                || Directory.Exists(Path.Combine(root, "third_party"))
                || Directory.Exists(Path.Combine(root, "port"))
                || Directory.Exists(Path.Combine(root, "pc_port"))));

        if (hasPortDirs) return "pc_port";

        string nameAndUrl = $"{rawFolderName} {title} {upstreamUrl}".ToLowerInvariant();
        if (nameAndUrl.Contains("pc-port", StringComparison.Ordinal)
            || nameAndUrl.Contains("pc_port", StringComparison.Ordinal)
            || nameAndUrl.Contains("pcport", StringComparison.Ordinal)
            || nameAndUrl.Contains("pc port", StringComparison.Ordinal)
            || nameAndUrl.Contains("-port)", StringComparison.Ordinal)
            || nameAndUrl.Contains("_port)", StringComparison.Ordinal)
            || nameAndUrl.Contains("recomp", StringComparison.Ordinal)
            || title.Trim().EndsWith(" pc", StringComparison.OrdinalIgnoreCase))
        {
            return "pc_port";
        }

        string lowerSummary = (readmeSummary ?? "").ToLowerInvariant();
        bool negatedPort = lowerSummary.Contains("not a pc port", StringComparison.Ordinal)
            || lowerSummary.Contains("not a native port", StringComparison.Ordinal);
        if (!negatedPort && (lowerSummary.Contains("native pc port", StringComparison.Ordinal)
            || lowerSummary.Contains("pc port", StringComparison.Ordinal)
            || lowerSummary.Contains("native port", StringComparison.Ordinal)))
        {
            return "pc_port";
        }

        return "decomp";
    }

    private static string DetectReferencePlatform(string root, string title, string? upstreamUrl, string readmeSummary)
    {
        string? splatPlat = TryDetectPlatformFromSplat(Directory.EnumerateFiles(root, "*.y*ml", SearchOption.TopDirectoryOnly).ToList());
        if (splatPlat is not null) return splatPlat;
        string configDir = Path.Combine(root, "config");
        if (Directory.Exists(configDir))
        {
            splatPlat = TryDetectPlatformFromSplat(Directory.EnumerateFiles(configDir, "*.y*ml", SearchOption.TopDirectoryOnly).ToList());
            if (splatPlat is not null) return splatPlat;
        }

        string combined = $"{title} {upstreamUrl} {readmeSummary}".ToLowerInvariant();
        if (Directory.Exists(Path.Combine(root, "ico2"))
            || Directory.Exists(Path.Combine(root, "sce"))
            || combined.Contains("ps2")
            || combined.Contains("playstation 2")
            || combined.Contains("kfiv")
            || combined.Contains("king's field")
            || combined.Contains("ico"))
        {
            return PlatformIds.Ps2;
        }
        if (Directory.Exists(Path.Combine(root, "src", "libultra"))
            || combined.Contains("n64")
            || combined.Contains("nintendo 64")
            || combined.Contains("libultra")
            || combined.Contains("f3dex")
            || combined.Contains("rt64")
            || combined.Contains("splat64"))
        {
            return PlatformIds.N64;
        }
        if (Directory.Exists(Path.Combine(root, "src", "psyq"))
            || combined.Contains("ps1")
            || combined.Contains("psx")
            || combined.Contains("psyq")
            || combined.Contains("playstation 1"))
        {
            return PlatformIds.Ps1;
        }
        if (combined.Contains("win32")
            || combined.Contains("d3d9")
            || combined.Contains("minhook")
            || combined.Contains("dxvk"))
        {
            return PlatformIds.Pc;
        }
        return "multi";
    }

    private static string? FormatUpstreamDisplay(string? upstreamUrl)
    {
        if (string.IsNullOrWhiteSpace(upstreamUrl)) return null;
        string s = upstreamUrl.Trim();
        if (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) s = s[8..];
        else if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) s = s[7..];
        if (s.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) s = s[..^4];
        return s;
    }

    public GolemAiContextSnapshot BuildAiContext(
        string hubRoot,
        ToolchainManagerService toolchain,
        IReadOnlyList<ResolvedProjectRecord> projects,
        string activePlatform,
        string? activeGame,
        string activeView,
        IReadOnlyList<ReferenceLibraryEntry>? precomputedReferences = null,
        bool computeLiveModDiffs = true)
    {
        GolemWorkspaceConfig config = LoadConfigReadOnly();

        var toolEntries = toolchain.Tools.Select(t =>
        {
            ToolchainScanResult scan = toolchain.InspectTool(t, hubRoot);
            return new AiToolchainEntry
            {
                Id = t.Id,
                Scope = t.Scope,
                Name = t.Name,
                Required = !t.IsOptional,
                Status = scan.Status.ToString(),
                Path = scan.ResolvedPath,
                Version = scan.VersionLabel
            };
        }).ToList();

        foreach (CustomToolchainItem customItem in config.CustomToolchainItems ?? [])
        {
            if (string.Equals(customItem.SourceKind, "local", StringComparison.OrdinalIgnoreCase))
            {
                bool exists = !string.IsNullOrWhiteSpace(customItem.LocalPath)
                    && (File.Exists(customItem.LocalPath) || Directory.Exists(customItem.LocalPath));
                toolEntries.Add(new AiToolchainEntry
                {
                    Id = customItem.Id,
                    Scope = "custom",
                    Name = customItem.Name,
                    Required = false,
                    Status = exists ? ToolchainStatus.DetectedExternal.ToString() : ToolchainStatus.NotInstalled.ToString(),
                    Path = exists ? customItem.LocalPath : null,
                    Version = "custom-local"
                });
            }
            else
            {
                ToolchainScanResult scan = toolchain.InspectTool(customItem.ToToolDef(), hubRoot);
                toolEntries.Add(new AiToolchainEntry
                {
                    Id = customItem.Id,
                    Scope = "custom",
                    Name = customItem.Name,
                    Required = false,
                    Status = scan.Status.ToString(),
                    Path = scan.ResolvedPath,
                    Version = scan.VersionLabel
                });
            }
        }

        var projectEntries = projects.Select(p =>
        {
            MetricCard? decompCard = p.Snapshot.HeroCards.FirstOrDefault(c => c.Title.Contains("Decomp", StringComparison.OrdinalIgnoreCase));
            string decompVal = decompCard?.Value ?? p.Snapshot.PrimaryPctLabel;
            string portVal = p.Snapshot.PortReport is not null
                ? $"{p.Snapshot.PortReport.PortPercent:0.0}% ({p.Snapshot.PortReport.WiredCount}/{p.Snapshot.PortReport.TotalCount})"
                : "0.0%";

            var slotsDict = new Dictionary<string, AiSlotState>
            {
                ["retail_media"] = new() { Path = p.Slots.RetailMedia, Exists = p.SlotStatus.HasRetailMedia },
                ["recomp"] = new() { Path = p.Slots.Recomp, Exists = p.SlotStatus.HasRecomp },
                ["decomp"] = new() { Path = p.Slots.Decomp, Exists = p.SlotStatus.HasDecomp },
                ["port"] = new() { Path = p.Slots.Port, Exists = p.SlotStatus.HasPort },
                ["progress"] = new() { Path = p.Slots.Progress, Exists = p.SlotStatus.HasProgress }
            };

            string? effectivePortDir = !string.IsNullOrWhiteSpace(p.PcPortDir) ? p.PcPortDir : p.Slots.Port;
            List<PortBugReportItem> allReports = PortBugReportService.ScanAndUnpackReports(effectivePortDir, p.Title);
            List<PortBugReportItem> openReports = allReports
                .Where(r => r.Status is "open" or "pinned")
                .Take(25)
                .ToList();

            AiPcDeployState? pcDeploy = null;
            if (string.Equals(p.Platform, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase))
            {
                PcDeployStatus ds = PcGameDeployService.GetDeployStatus(p.PcInstallDir, effectivePortDir);
                pcDeploy = new AiPcDeployState
                {
                    IsDeployed = ds.IsDeployed,
                    DeployedFiles = ds.DeployedFileCount,
                    BackedUpFiles = ds.BackedUpFileCount,
                    StageFiles = ds.StageFileCount,
                    StageDir = ds.StageDir
                };
            }

            return new AiProjectEntry
            {
                Title = p.Title,
                Platform = p.Platform,
                Mode = p.Mode,
                Source = p.Source,
                IsRomCopied = p.IsRomCopied,
                IsRomDisconnected = p.IsRomDisconnected,
                RomPath = p.RomFilePath,
                PcInstallDir = p.PcInstallDir,
                IntakeDir = string.Equals(p.Platform, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(p.SemanticDir)
                    ? Path.Combine(p.SemanticDir, "intake")
                    : null,
                PcDeploy = pcDeploy,
                SemanticDir = p.SemanticDir,
                PcPortDir = p.PcPortDir,
                PortLogPath = !string.IsNullOrWhiteSpace(effectivePortDir)
                    ? PortLogService.ResolveLogPath(effectivePortDir)
                    : null,
                RootPath = p.RootPath,
                ManifestPath = p.ManifestPath,
                DecompPct = decompVal,
                PortPct = portVal,
                OpenBugReportCount = openReports.Count,
                BugReports = openReports.Select(r => new AiBugReportEntry
                {
                    Id = r.Id,
                    Status = r.Status,
                    Timestamp = r.Timestamp,
                    VBlank = r.VBlank,
                    NotePreview = r.NotePreview,
                    Origin = r.Origin,
                    RequiresUserInspection = r.RequiresUserInspection,
                    InspectionReason = r.InspectionReason,
                    UnpackedDir = r.UnpackedDir,
                    ZipSizeBytes = r.ZipSizeBytes,
                    Files = r.Files
                }).ToList(),
                Slots = slotsDict,
                Steps = p.Snapshot.PipelineSteps.Select(s => new AiStepEntry
                {
                    Step = s.StepNumber,
                    Label = s.Label,
                    Value = s.Value,
                    Percent = s.Percent
                }).ToList()
            };
        }).ToList();

        var refEntries = (precomputedReferences ?? ScanReferenceLibrary()).Select(r => new AiReferenceLibraryEntry
        {
            Title = r.Title,
            Platform = r.Platform,
            Category = r.Category,
            Path = r.Path,
            UpstreamUrl = r.UpstreamUrl,
            SourceFiles = r.SourceFileCount,
            SizeBytes = r.SizeBytes,
            Summary = r.Summary,
            ReadOnlyVanilla = r.ReadOnlyVanilla
        }).ToList();

        var blueprintEntries = BlueprintService.ScanBlueprints(BlueprintsRoot).Select(b => new AiBlueprintEntry
        {
            Id = b.Id,
            Title = b.Title,
            Category = b.Category,
            Platforms = b.Platforms,
            Genre = b.Genre,
            DonorGame = b.DonorGame,
            Summary = b.Summary,
            Tags = b.Tags,
            ChecklistCount = b.Checklist.Count,
            FilePath = b.FilePath
        }).ToList();

        var communityPortEntries = config.CommunityPorts.Select(cp => new AiCommunityPortEntry
        {
            Id = cp.Id,
            Title = cp.Title,
            Platform = cp.Platform,
            InstallPath = cp.InstallPath,
            SourceRepoPath = cp.SourceRepoPath,
            UpstreamUrl = cp.UpstreamUrl,
            ExeRelativePath = cp.ExeRelativePath,
            PortTier = cp.PortTier,
            RecompEngine = cp.RecompEngine,
            ModLoadDirectory = cp.ModLoadDirectory,
            AttachedDecompPath = cp.AttachedDecompPath
        }).ToList();

        var modEntries = config.ModProjects.Select(m =>
        {
            ModSnapshotStoreStats snapStats = ModWorkspaceService.GetSnapshotStoreStats(m);
            int changed = 0;
            try
            {
                ModDiffSummary? diff = computeLiveModDiffs
                    ? (Directory.Exists(m.VanillaPath) && Directory.Exists(m.ModdedPath) ? ModWorkspaceService.ComputeLiveDiff(m) : null)
                    : ModWorkspaceService.TryGetCachedLiveDiff(m);
                changed = diff?.TotalChangedCount ?? 0;
            }
            catch { }

            string contractPath = CommunityPortService.GetContractPath(m);
            return new AiModProjectEntry
            {
                Id = m.Id,
                Title = m.Title,
                Origin = m.Origin,
                Platform = m.Platform,
                Status = m.Status,
                HoldNote = m.HoldNote,
                ModOverview = m.ModOverview,
                BlueprintIds = m.BlueprintIds,
                CustomScopeNotes = m.CustomScopeNotes,
                Tags = m.Tags,
                WorkspaceRoot = m.WorkspaceRoot,
                VanillaPath = m.VanillaPath,
                ModdedPath = m.ModdedPath,
                WorkshopPath = m.WorkshopPath,
                DecompPath = m.DecompPath,
                ExeRelativePath = m.ExeRelativePath,
                UseHardlinks = m.UseHardlinks,
                ChangedFiles = changed,
                SnapshotCount = snapStats.SnapshotCount,
                LastSnapshotUtc = m.LastSnapshotUtc,
                CommunityPortId = m.CommunityPortId,
                ModApproach = m.ModApproach,
                UpstreamPortUrl = m.UpstreamPortUrl,
                PortSourcePath = m.PortSourcePath,
                ReferenceSdkPath = m.ReferenceSdkPath,
                ModContractPath = File.Exists(contractPath) ? contractPath : null
            };
        }).ToList();

        return new GolemAiContextSnapshot
        {
            SchemaVersion = 1,
            GeneratedAtUtc = DateTime.UtcNow.ToString("O"),
            GolemRoot = GolemRoot,
            ToolchainRoot = toolchain.ToolchainRoot,
            RomsRoot = RomsRoot,
            SemanticRoot = SemanticRoot,
            PcPortRoot = PcPortRoot,
            ReferenceLibraryRoot = ReferenceLibraryRoot,
            BlueprintsRoot = BlueprintsRoot,
            VaultRoot = VaultRoot,
            ForAgentsPath = ForAgentsPath,
            HubRoot = hubRoot,
            DefaultWorkspaceRoot = config.DefaultWorkspaceRoot,
            DownloadToolsAsNeeded = config.DownloadToolsAsNeeded,
            RomSourceFolders = config.RomSourceFolders.Select(r => new AiRomSourceFolderEntry
            {
                Path = r.Path,
                Label = r.Label,
                LastScannedUtc = r.LastScannedUtc
            }).ToList(),
            WatchedRoots = config.WatchedRoots.Select(w => new AiWatchedRootEntry
            {
                Path = w.Path,
                Label = w.Label,
                Enabled = w.Enabled
            }).ToList(),
            ActiveSelection = new AiActiveSelection
            {
                Platform = activePlatform,
                Game = activeGame,
                View = activeView
            },
            Toolchain = toolEntries,
            Projects = projectEntries,
            ReferenceLibrary = refEntries,
            Blueprints = blueprintEntries,
            CommunityPorts = communityPortEntries,
            Mods = modEntries,
            AgentNotes = new AiAgentNotes
            {
                SourceOrganization = DefaultSourceOrganizationNote,
                PcPortStandards = DefaultPcPortStandardsNote,
                UserNotes = config.LlmNotes?.Trim() ?? ""
            }
        };
    }

    public string WriteAiContextSnapshot(
        string hubRoot,
        ToolchainManagerService toolchain,
        IReadOnlyList<ResolvedProjectRecord> projects,
        string activePlatform,
        string? activeGame,
        string activeView,
        IReadOnlyList<ReferenceLibraryEntry>? precomputedReferences = null,
        bool computeLiveModDiffs = true)
    {
        GolemAiContextSnapshot ctx = BuildAiContext(
            hubRoot,
            toolchain,
            projects,
            activePlatform,
            activeGame,
            activeView,
            precomputedReferences,
            computeLiveModDiffs);
        Directory.CreateDirectory(GolemRoot);
        string tmp = ContextFilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(ctx, JsonOptions) + "\n");
        File.Move(tmp, ContextFilePath, overwrite: true);
        return ContextFilePath;
    }

    public string BuildAiHandoffPrompt(string hubRoot)
    {
        string exePath = Path.Combine(GolemRoot, "Golem.exe");
        string userNotes = LoadConfigReadOnly().LlmNotes?.Trim() ?? "";
        string prompt = $$$"""
            # Golem Agent & Working Environment Handshake

            1. Read `{{{ForAgentsPath}}}` first — it is a lean Table of Contents linking to focused topic docs under `{{{Path.Combine(GolemRoot, "agent_docs")}}}` (load only the guide you need so you keep working memory light).
            2. Read `{{{ContextFilePath}}}` (or run `"{{{exePath}}}" --status-json`) for live paths:
               - `roms_root`: `{{{RomsRoot}}}` (`n64/`, `ps1/`, `ps2/`)
               - `semantic_root`: `{{{SemanticRoot}}}`
               - `pc_port_root`: `{{{PcPortRoot}}}`
               - `reference_library_root`: `{{{ReferenceLibraryRoot}}}` (strictly READ-ONLY vanilla upstream decomps & PC ports for AI lookup)
               - `blueprints_root`: `{{{BlueprintsRoot}}}` (`blueprints[]` — reusable recomp & PC port boilerplates such as `modern-movement`)
               - `vault_root`: `{{{VaultRoot}}}` (gitignored user-local harvest DBs — never commit or share online)
               - `toolchain[]`: exact paths and readiness of every tool
               - `projects[]`: every connected ROM/game with `rom_path`, `pc_install_dir`, `intake_dir`, `pc_deploy`, `semantic_dir`, `pc_port_dir`, `is_disconnected`, and live pipeline progress
               - `reference_library[]`: vanilla upstream reference decomps and PC ports (`read_only_vanilla: true`) you can consult for SDK/struct/renderer patterns
               - `projects[].bug_reports[]`: auto-unpacked F12 in-game bug reports (`note.txt`, `screenshot.jpg` or `.png`, `state.json`, `settings.json`, `audio_last20s.wav`) — whenever the user asks to "check the bug report", read the unpacked files directly from `unpacked_dir`. Autonomous/LLM smoke bundles without `requires_user_inspection: true` + `inspection_reason` are auto-purged; any autonomous report intended for human eyes MUST specify both in `state.json` or `note.txt`.
               - `agent_notes`: standing source-organization rules and any custom user instructions

            ## Rules
            - NEVER write to, rename, or delete anything inside a user's external ROMs folder (`rom_source_folders`), mutate retail ROMs in `roms/`, or modify vanilla files inside `reference_library/` / `reference_library[]`.
            - **Linked PC Games (`platform: "pc"`):** Treat `pc_install_dir` as read-only. Analyze ONLY the frozen `.exe`/`.dll` snapshot inside `semantic/<Game>/intake/`, keep all clean C/C++ decomp & mod code strictly isolated inside `semantic/<Game>/` and `pc port/<Game>/`, and build outputs into `pc port/<Game>/out/` (or `deploy/`). Never manually edit `pc_install_dir` — Golem handles **Deploy to Game**, **Restore Vanilla**, and **Export Clean Release (.zip)** deterministically.
            - NEVER commit, publish, or copy copyrighted files from `vault/` into clean-room repos or exports.
            - Do all lifting, recompilation, C99 authoring, and progress updates inside `semantic/<RomName>/`.
            - Pre-sort lifted C99 into human-readable subsystem folders/files under `src/game/<subsystem>/<topic>.c` (e.g. `boot/`, `render/`, `field/`, `combat/`, `menu/`, `audio/`). NEVER create address-band or wave-numbered files (`*_band_XX_wY.c`) or wave-prefixed symbols (`*_w10_*`).
            - Put shared structs in `include/types/` instead of duplicating per file, start each `.c` file with a 1–2 line plain-English comment, and never leave foreign template folders (`include/kf4/`, `kf4_*`) or splat shims in clean exports.
            - Finish Clean C (Stage 3), Oracle Verify (Stage 4), and Decomp Ready (Stage 5: zero hex globals `g*_80xxxxxx`, zero `func_80xxxxxx` calls/comments, zero raw `*S32ToPtr`/`*ByteAdd` helpers, modular `<1800`-line files per topic, and sanitized GitHub export) before starting a native PC port in `pc port/<RomName>/` — full decompilation produces noticeably better port performance and cleaner integration.
            - **Mandatory Automatic Post-Vanilla-Smoke-Test Prerequisites:** As the final step immediately after a console PC port (`N64`, `PS1`, `PS2`) passes its vanilla 30-second live smoke test, implement and re-verify **every** blueprint in `blueprints/` (`{{{BlueprintsRoot}}}`) tagged `genre: Prerequisite` whose `platforms` matches `all` or that game's platform (including **Mouse Menus** `blueprints/universal-menu-mouse-ux.md` on every PC port, **Golem Overlay** `blueprints/golem-f1-overlay.md` on console ports, and for every **N64** game **N64 Controller & Rumble Combo Pak** `blueprints/n64-controller-rumble-pak.md`). `PC`-only `Prerequisite` blueprints (`100% Portable PC Game` in `blueprints/pc-full-portability.md`) are triggered manually by the user.
            """;

        if (!string.IsNullOrEmpty(userNotes))
        {
            prompt += $"\n## User Notes for LLM\n{userNotes}\n";
        }
        return prompt;
    }

    public static void RunSelfTest()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"golem_ws_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            string golemDir = Path.Combine(tempRoot, "golem_app");
            string workspaceDir = Path.Combine(tempRoot, "MyWorkspace");
            Directory.CreateDirectory(golemDir);
            Directory.CreateDirectory(workspaceDir);

            var ws = new WorkspaceRegistryService(golemDir);
            var tc = new ToolchainManagerService(golemDir);
            var providers = PlatformRegistry.CreateDefaultProviders();

            PortBugReportService.RunSelfTest();
            PortLogService.RunSelfTest();

            // 1. Auto-detect custom N64 layout (no manifest yet)
            string customN64 = Path.Combine(tempRoot, "CustomN64Game");
            Directory.CreateDirectory(Path.Combine(customN64, "recomp", "src"));
            Directory.CreateDirectory(Path.Combine(customN64, "decomp", "docs", "progress"));
            File.WriteAllBytes(Path.Combine(customN64, "game.z64"), [0x80, 0x37, 0x12, 0x40]);
            File.WriteAllText(Path.Combine(customN64, "recomp", "src", "main.c"), "int main(void) { return 0; }\n");

            FolderInspectionResult n64Insp = InspectFolder(customN64);
            if (n64Insp.DetectedPlatform != PlatformIds.N64
                || !n64Insp.SlotStatus.HasRetailMedia
                || !n64Insp.SlotStatus.HasRecomp
                || !n64Insp.SlotStatus.HasDecomp)
            {
                throw new InvalidOperationException("InspectFolder failed to detect custom N64 slots.");
            }

            // 2. Connect with WriteLocalManifest = false (must NOT touch user folder)
            ws.ConnectProject(new ConnectedProjectEntry
            {
                Title = "Custom N64",
                Platform = PlatformIds.N64,
                RootPath = customN64,
                Mode = "semantic",
                WriteLocalManifest = false,
                Slots = n64Insp.DetectedSlots
            });
            if (File.Exists(Path.Combine(customN64, ManifestFileName)))
            {
                throw new InvalidOperationException("WriteLocalManifest=false unexpectedly wrote golem.project.json.");
            }

            // 3. Connect a PS2 project WITH WriteLocalManifest = true
            string customPs2 = Path.Combine(tempRoot, "CustomPs2Game");
            Directory.CreateDirectory(Path.Combine(customPs2, "port", "overlay"));
            File.WriteAllText(Path.Combine(customPs2, "port", "overlay", "overlay.cpp"), "// Sharpen\n");
            FolderInspectionResult ps2Insp = InspectFolder(customPs2);
            if (ps2Insp.DetectedPlatform != PlatformIds.Ps2)
            {
                throw new InvalidOperationException($"Expected PS2 detection, got {ps2Insp.DetectedPlatform}.");
            }
            ws.ConnectProject(new ConnectedProjectEntry
            {
                Title = "Custom PS2",
                Platform = PlatformIds.Ps2,
                RootPath = customPs2,
                Mode = "semantic",
                WriteLocalManifest = true,
                Slots = ps2Insp.DetectedSlots
            });
            if (!File.Exists(Path.Combine(customPs2, ManifestFileName)))
            {
                throw new InvalidOperationException("WriteLocalManifest=true did not write golem.project.json.");
            }

            // 4. Scaffold new PS1 project + add watched root with a flat PC project
            ConnectedProjectEntry scaffolded = ws.ScaffoldNewProject("Fresh PS1 Test", PlatformIds.Ps1, workspaceDir);
            if (!Directory.Exists(Path.Combine(scaffolded.RootPath, "blackbox"))
                || !File.Exists(Path.Combine(scaffolded.RootPath, ManifestFileName)))
            {
                throw new InvalidOperationException("ScaffoldNewProject did not create expected PS1 directories & manifest.");
            }

            string watchedPc = Path.Combine(workspaceDir, "PC Games", "FlatPcProj");
            Directory.CreateDirectory(Path.Combine(watchedPc, "decompiled", "ghidra_dump", "macro"));
            File.WriteAllText(Path.Combine(watchedPc, "decompiled", "ghidra_dump", "macro", "observer_telemetry.json"),
                "{\"binary_name\":\"flat.exe\",\"total_binary_functions\":10,\"engine_functions\":5,\"verified_functions\":2}");
            ws.AddWatchedRoot(workspaceDir, "MyWorkspace");

            // 5. Resolve all without duplicates + write AI context
            var (byPlat, allRecords) = ws.ResolveAllProjects(tempRoot, providers);
            if (allRecords.Count != 4
                || allRecords.Select(r => NormalizePathKey(r.RootPath)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 4)
            {
                throw new InvalidOperationException($"Expected 4 unique resolved projects, got {allRecords.Count}.");
            }

            string ctxPath = ws.WriteAiContextSnapshot(tempRoot, tc, allRecords, PlatformIds.Ps2, "Custom PS2", "workspace");
            if (!File.Exists(ctxPath))
            {
                throw new InvalidOperationException("WriteAiContextSnapshot did not create golem_context.json.");
            }
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(ctxPath));
            if (!doc.RootElement.TryGetProperty("projects", out JsonElement projEl) || projEl.GetArrayLength() != 4
                || !doc.RootElement.TryGetProperty("toolchain", out JsonElement tcEl) || tcEl.GetArrayLength() == 0)
            {
                throw new InvalidOperationException("golem_context.json missing expected projects or toolchain arrays.");
            }

            // 6. ROM-first scan, non-ROM filtering, copy, link-in-place, disconnect & reconnect
            string golemRomEnv = Path.Combine(tempRoot, "golem_rom_env");
            string romSrcDir = Path.Combine(tempRoot, "UserRoms");
            string romMovedDir = Path.Combine(tempRoot, "UserRomsMoved");
            Directory.CreateDirectory(golemRomEnv);
            Directory.CreateDirectory(romSrcDir);
            Directory.CreateDirectory(romMovedDir);

            // Create valid ROMs + non-ROM noise
            string n64Rom = Path.Combine(romSrcDir, "TestGame64 (U).z64");
            string ps2Iso = Path.Combine(romSrcDir, "TestPs2.iso");
            string ps1Cue = Path.Combine(romSrcDir, "TestPs1.cue");
            string ps1Bin = Path.Combine(romSrcDir, "TestPs1 (Track 1).bin");
            File.WriteAllBytes(n64Rom, new byte[4096]);
            File.WriteAllBytes(ps2Iso, new byte[4096]);
            File.WriteAllBytes(ps1Bin, new byte[4096]);
            File.WriteAllText(ps1Cue, "FILE \"TestPs1 (Track 1).bin\" BINARY\n  TRACK 01 MODE2/2352\n    INDEX 01 00:00:00\n");

            // Noise files that MUST be ignored
            File.WriteAllText(Path.Combine(romSrcDir, "readme.txt"), "ignore");
            File.WriteAllBytes(Path.Combine(romSrcDir, "cover.png"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(romSrcDir, "save.sav"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(romSrcDir, "archive.zip"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(romSrcDir, "tiny_bios.bin"), new byte[256]);
            int beforeExtFiles = Directory.GetFiles(romSrcDir).Length;

            var romWs = new WorkspaceRegistryService(golemRomEnv);
            RomFolderScanResult scan = ScanRomsFolder(romSrcDir);
            if (scan.Candidates.Count != 3 || scan.IgnoredNonRomCount < 5)
            {
                throw new InvalidOperationException($"Expected 3 ROM candidates and >=5 ignored files, got {scan.Candidates.Count} / {scan.IgnoredNonRomCount}.");
            }

            // Copy first ROM (N64) into Golem/roms/n64
            DiscoveredRomCandidate n64Cand = scan.Candidates.First(c => c.DetectedPlatform == PlatformIds.N64);
            romWs.CopyRomsIntoGolemAsync(romSrcDir, [n64Cand], null, CancellationToken.None).GetAwaiter().GetResult();
            string copiedN64Path = Path.Combine(romWs.GetRomsConsoleDir(PlatformIds.N64), Path.GetFileName(n64Rom));
            if (!File.Exists(copiedN64Path)
                || !Directory.Exists(Path.Combine(romWs.SemanticRoot, n64Cand.RomName, "decomp", "src", "libultra"))
                || !Directory.Exists(Path.Combine(romWs.PcPortRoot, n64Cand.RomName, "cmake")))
            {
                throw new InvalidOperationException("CopyRomsIntoGolemAsync did not create console-split roms/n64 + semantic/pc port layout.");
            }

            // Link PS2 ISO in place, then move it to simulate disconnect -> reconnect
            DiscoveredRomCandidate ps2Cand = scan.Candidates.First(c => c.FileName == "TestPs2.iso");
            romWs.LinkRomsInPlace(romSrcDir, [ps2Cand]);
            if (Directory.GetFiles(romSrcDir).Length != beforeExtFiles)
            {
                throw new InvalidOperationException("External ROMs folder file count changed unexpectedly.");
            }

            var (_, beforeMoveRecs) = romWs.ResolveAllProjects(golemRomEnv, providers);
            if (beforeMoveRecs.Any(r => r.IsRomDisconnected))
            {
                throw new InvalidOperationException("Linked/copied ROMs should not be disconnected before moving.");
            }

            string movedIsoPath = Path.Combine(romMovedDir, "TestPs2.iso");
            File.Move(ps2Iso, movedIsoPath);
            var (_, afterMoveRecs) = romWs.ResolveAllProjects(golemRomEnv, providers);
            ResolvedProjectRecord? ps2Rec = afterMoveRecs.FirstOrDefault(r => r.Title == "TestPs2");
            if (ps2Rec is null || !ps2Rec.IsRomDisconnected)
            {
                throw new InvalidOperationException("Moved linked ROM was not detected as disconnected.");
            }

            int reconnected = romWs.ReconnectRomsFromFolder(romMovedDir);
            var (_, afterReconnectRecs) = romWs.ResolveAllProjects(golemRomEnv, providers);
            if (reconnected != 1 || afterReconnectRecs.Any(r => r.IsRomDisconnected))
            {
                throw new InvalidOperationException("ReconnectRomsFromFolder failed to restore disconnected ROM.");
            }

            // 6b. Smart folder scan (non-recursive default vs recursive, plus PC game .bin false-positive guard)
            string smartRoot = Path.Combine(tempRoot, "SmartCollection");
            string smartNestedRomDir = Path.Combine(smartRoot, "N64");
            string smartPcDir = Path.Combine(smartRoot, "MyPcGame");
            Directory.CreateDirectory(smartNestedRomDir);
            Directory.CreateDirectory(smartPcDir);
            File.WriteAllBytes(Path.Combine(smartNestedRomDir, "NestedGame.z64"), new byte[4096]);
            byte[] smartExe = new byte[128];
            smartExe[0] = (byte)'M'; smartExe[1] = (byte)'Z';
            BitConverter.GetBytes(0x40).CopyTo(smartExe, 0x3C);
            smartExe[0x40] = (byte)'P'; smartExe[0x41] = (byte)'E';
            BitConverter.GetBytes((ushort)0x014C).CopyTo(smartExe, 0x44);
            File.WriteAllBytes(Path.Combine(smartPcDir, "MyPcGame.exe"), smartExe);
            File.WriteAllBytes(Path.Combine(smartPcDir, "assets.bin"), new byte[2 * 1024 * 1024]);

            SmartGameFolderScanResult nonRecSmart = ScanGamesFolderSmart(smartRoot, recursiveOverride: false);
            if (nonRecSmart.RomCandidates.Count != 0 || nonRecSmart.PcGameCandidates.Count != 0 || !nonRecSmart.HadSubdirectories)
            {
                throw new InvalidOperationException(
                    $"Non-recursive smart scan expected 0 top-level candidates and HadSubdirectories=true, got rom={nonRecSmart.RomCandidates.Count}, pc={nonRecSmart.PcGameCandidates.Count}, subdirs={nonRecSmart.HadSubdirectories}.");
            }
            SmartGameFolderScanResult recSmart = ScanGamesFolderSmart(smartRoot, recursiveOverride: true);
            if (recSmart.RomCandidates.Count != 1
                || recSmart.RomCandidates[0].RomName != "NestedGame"
                || recSmart.PcGameCandidates.Count != 1
                || recSmart.PcGameCandidates[0].Title != "MyPcGame")
            {
                throw new InvalidOperationException(
                    $"Recursive smart scan failed: roms={recSmart.RomCandidates.Count}, pcs={recSmart.PcGameCandidates.Count}.");
            }

            // 7. Reference Library discovery (local vanilla decomp + externally linked PC port)
            string localRef = Path.Combine(ws.ReferenceLibraryRoot, "SampleVanillaDecomp");
            Directory.CreateDirectory(Path.Combine(localRef, ".git"));
            Directory.CreateDirectory(Path.Combine(localRef, "src"));
            File.WriteAllText(Path.Combine(localRef, "symbol_addrs.txt"), "main = 0x80000400;\n");
            File.WriteAllText(Path.Combine(localRef, "src", "main.c"), "int main(void) { return 0; }\n");
            File.WriteAllText(Path.Combine(localRef, ".git", "config"), "[remote \"origin\"]\n\turl = https://github.com/example/sample-n64-decomp.git\n");

            string extPortRef = Path.Combine(tempRoot, "ExternalPortRef");
            Directory.CreateDirectory(Path.Combine(extPortRef, "port"));
            File.WriteAllText(Path.Combine(extPortRef, "CMakeLists.txt"), "project(sample_port)\n");
            File.WriteAllText(Path.Combine(extPortRef, "port", "main.cpp"), "int main() { return 0; }\n");
            ws.AddReferenceFolder(extPortRef, "Sample PC Port");

            List<ReferenceLibraryEntry> refList = ws.ScanReferenceLibrary();
            ReferenceLibraryEntry? localHit = refList.FirstOrDefault(r => r.Title == "SampleVanillaDecomp");
            ReferenceLibraryEntry? extHit = refList.FirstOrDefault(r => r.Title == "Sample PC Port");
            if (localHit is null
                || !localHit.ReadOnlyVanilla
                || localHit.Category != "decomp"
                || !string.Equals(localHit.UpstreamUrl, "https://github.com/example/sample-n64-decomp.git", StringComparison.Ordinal)
                || extHit is null
                || !extHit.IsLinkedExternal
                || extHit.Category != "pc_port")
            {
                throw new InvalidOperationException("ScanReferenceLibrary failed to discover expected local/linked reference entries.");
            }
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static List<string> ParseCueCompanionFiles(string cuePath, string dir)
    {
        var list = new List<string>();
        try
        {
            foreach (string line in File.ReadLines(cuePath))
            {
                Match m = CueFileDirectiveRegex.Match(line);
                if (!m.Success) continue;
                string rel = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                if (string.IsNullOrWhiteSpace(rel)) continue;
                string cand = Path.Combine(dir, Path.GetFileName(rel));
                if (File.Exists(cand) && !list.Contains(cand, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(Path.GetFullPath(cand));
                }
            }
        }
        catch { }
        return list;
    }

    private static string DetectRomPlatform(string fullPath, string relPath, long sizeBytes)
    {
        string ext = Path.GetExtension(fullPath).ToLowerInvariant();
        if (ext is ".z64" or ".v64" or ".n64") return PlatformIds.N64;
        if (ext is ".wua" or ".wux" or ".wud") return PlatformIds.WiiU;
        if (ext == ".cso") return PlatformIds.Psp;
        if (ext == ".vpk") return PlatformIds.PsVita;

        string upperRel = relPath.ToUpperInvariant();
        if (upperRel.Contains("PS VITA") || upperRel.Contains("PSVITA") || upperRel.Contains("PLAYSTATION VITA") || upperRel.Contains("VITA")) return PlatformIds.PsVita;
        if (upperRel.Contains("PSP") || upperRel.Contains("PLAYSTATION PORTABLE")) return PlatformIds.Psp;
        if (upperRel.Contains("SATURN") || upperRel.Contains("SEGA SATURN")) return PlatformIds.Saturn;
        if (upperRel.Contains("WIIU") || upperRel.Contains("WII U")) return PlatformIds.WiiU;
        if (upperRel.Contains("PS1") || upperRel.Contains("PSX") || upperRel.Contains("PLAYSTATION 1")) return PlatformIds.Ps1;
        if (upperRel.Contains("PS2") || upperRel.Contains("PLAYSTATION 2")) return PlatformIds.Ps2;
        if (upperRel.Contains("N64") || upperRel.Contains("NINTENDO 64") || upperRel.Contains("NINTEDO 64")) return PlatformIds.N64;

        if (ext == ".cue")
        {
            return sizeBytes > 750L * 1024L * 1024L ? PlatformIds.Ps2 : PlatformIds.Ps1;
        }

        if (ext == ".iso")
        {
            try
            {
                using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                int toRead = (int)Math.Min(512 * 1024, fs.Length);
                if (toRead > 0)
                {
                    byte[] buf = new byte[toRead];
                    int read = fs.Read(buf, 0, toRead);
                    string ascii = Encoding.ASCII.GetString(buf, 0, read);
                    if (ascii.Contains("BOOT2", StringComparison.OrdinalIgnoreCase)) return PlatformIds.Ps2;
                    if (ascii.Contains("PLAYSTATION", StringComparison.OrdinalIgnoreCase) && sizeBytes <= 730L * 1024L * 1024L)
                    {
                        return PlatformIds.Ps1;
                    }
                }
            }
            catch { }
        }

        return PlatformIds.Ps2;
    }

    private static string ResolveUniqueRomStem(GolemWorkspaceConfig cfg, DiscoveredRomCandidate cand)
    {
        string baseStem = string.IsNullOrWhiteSpace(cand.RomName)
            ? Path.GetFileNameWithoutExtension(cand.FileName)
            : cand.RomName;
        string candNorm = NormalizePathKey(cand.FullPath);

        bool conflict = cfg.ConnectedRoms.Any(r =>
            string.Equals(r.RomName, baseStem, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(NormalizePathKey(r.OriginalSourcePath), candNorm, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(NormalizePathKey(r.RomFilePath), candNorm, StringComparison.OrdinalIgnoreCase));

        if (!conflict) return baseStem;

        string extTag = Path.GetExtension(cand.FileName).TrimStart('.').ToLowerInvariant();
        string disambiguated = string.IsNullOrWhiteSpace(extTag) ? $"{baseStem} (2)" : $"{baseStem} ({extTag})";
        int n = 2;
        while (cfg.ConnectedRoms.Any(r => string.Equals(r.RomName, disambiguated, StringComparison.OrdinalIgnoreCase)))
        {
            disambiguated = $"{baseStem} ({extTag}-{n++})";
        }
        return disambiguated;
    }

    private static async Task CopySingleFileAtomicAsync(
        string srcPath,
        string dstPath,
        Action<long> onBytesCopied,
        CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dstPath)!);
        string tmpPath = dstPath + ".golem_tmp";
        long copiedForFile = 0;
        byte[] buffer = new byte[1024 * 1024];

        try
        {
            await using (var src = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.Read, buffer.Length, useAsync: true))
            await using (var dst = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, buffer.Length, useAsync: true))
            {
                int read;
                while ((read = await src.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    copiedForFile += read;
                    onBytesCopied(copiedForFile);
                }
            }
            File.Move(tmpPath, dstPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }
    }

    private static bool DirectoryHasAnyFile(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;
        try { return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Any(); }
        catch { return false; }
    }

    private static long SafeFileLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0L; }
    }

    private static void ScanConventionSubfoldersInWatchedRoot(
        string watchedRoot,
        Action<string, string, string, string, string, bool, ProjectSlotMap, string?> addResolved,
        HashSet<string> seenDirs)
    {
        var candidates = new (string PlatformId, string[] Subfolders)[]
        {
            (PlatformIds.N64, ["Nintendo 64", "Nintedo 64", "N64"]),
            (PlatformIds.Ps2, ["PlayStation 2", "PS2"]),
            (PlatformIds.Ps1, ["PlayStation 1", "PS1"]),
            (PlatformIds.Pc, ["PC Games", "PC"])
        };

        foreach ((string platId, string[] names) in candidates)
        {
            foreach (string folderName in names)
            {
                string platDir = Path.Combine(watchedRoot, folderName);
                if (!Directory.Exists(platDir)) continue;

                var gameParents = new List<string>();
                if (platId == PlatformIds.Pc && Directory.Exists(Path.Combine(platDir, "training_data", "games")))
                {
                    gameParents.Add(Path.Combine(platDir, "training_data", "games"));
                }
                if (Directory.Exists(Path.Combine(platDir, "games")))
                {
                    gameParents.Add(Path.Combine(platDir, "games"));
                }
                gameParents.Add(platDir);

                foreach (string parent in gameParents)
                {
                    try
                    {
                        foreach (string dir in Directory.GetDirectories(parent).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                        {
                            string name = Path.GetFileName(dir);
                            if (name is "docs" or "utilities" or "iso" or "games" or "training_data" or "pipeline" or "codex")
                            {
                                continue;
                            }
                            if (seenDirs.Contains(NormalizePathKey(dir))) continue;

                            FolderInspectionResult insp = InspectFolder(dir);
                            string effectivePlat = insp.ExistingManifestPath is not null ? insp.DetectedPlatform : platId;
                            addResolved(
                                insp.SuggestedTitle,
                                effectivePlat,
                                dir,
                                insp.SuggestedMode,
                                insp.ExistingManifestPath is not null ? "Manifest" : "Watched",
                                insp.ExistingManifestPath is not null,
                                insp.DetectedSlots,
                                insp.ExistingManifestPath);
                        }
                    }
                    catch { }
                }
            }
        }
    }

    private static IEnumerable<string> FindManifestDirs(string root, int maxDepth)
    {
        var results = new List<string>();
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((root, 0));

        while (queue.Count > 0)
        {
            (string dir, int depth) = queue.Dequeue();
            if (FindManifestPath(dir) is not null)
            {
                results.Add(dir);
                continue;
            }
            if (depth >= maxDepth) continue;

            try
            {
                foreach (string sub in Directory.GetDirectories(dir))
                {
                    string name = Path.GetFileName(sub);
                    if (SkipScanDirs.Contains(name) || name.StartsWith(".", StringComparison.Ordinal)) continue;
                    queue.Enqueue((sub, depth + 1));
                }
            }
            catch { }
        }

        return results;
    }

    private static SlotStatusSummary EvaluateSlotStatus(string rootPath, ProjectSlotMap slots, string? manifestPath)
    {
        bool ExistsPath(string? p)
        {
            string? resolved = ResolveSlotPath(rootPath, p);
            if (string.IsNullOrWhiteSpace(resolved)) return false;
            if (File.Exists(resolved)) return true;
            if (Directory.Exists(resolved))
            {
                try { return Directory.EnumerateFileSystemEntries(resolved).Any(); }
                catch { return true; }
            }
            return false;
        }

        return new SlotStatusSummary
        {
            HasRetailMedia = ExistsPath(slots.RetailMedia),
            HasRecomp = ExistsPath(slots.Recomp),
            HasDecomp = ExistsPath(slots.Decomp),
            HasPort = ExistsPath(slots.Port),
            HasProgress = ExistsPath(slots.Progress),
            HasManifest = !string.IsNullOrWhiteSpace(manifestPath) && File.Exists(manifestPath)
        };
    }

    private static string? FindDecompSlot(string root, List<string> dirs)
    {
        string[] direct = ["decomp", "decompiled"];
        foreach (string name in direct)
        {
            string cand = Path.Combine(root, name);
            if (Directory.Exists(cand)) return cand;
        }

        string? suffixed = dirs.FirstOrDefault(d =>
            Path.GetFileName(d).EndsWith("-decomp", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(d).EndsWith("_decomp", StringComparison.OrdinalIgnoreCase));
        if (suffixed is not null) return suffixed;

        if (Directory.Exists(Path.Combine(root, "src"))
            && (Directory.Exists(Path.Combine(root, "docs", "progress"))
                || File.Exists(Path.Combine(root, "splat.yaml"))
                || File.Exists(Path.Combine(root, "symbol_addrs.txt"))))
        {
            return root;
        }
        return null;
    }

    private static string? FindPortSlot(string root, List<string> dirs)
    {
        string[] direct = ["native_port", "port", "rt64"];
        foreach (string name in direct)
        {
            string cand = Path.Combine(root, name);
            if (Directory.Exists(cand)) return cand;
        }

        string? suffixed = dirs.FirstOrDefault(d =>
            Path.GetFileName(d).EndsWith("-port", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(d).EndsWith("_port", StringComparison.OrdinalIgnoreCase));
        if (suffixed is not null) return suffixed;

        if (File.Exists(Path.Combine(root, "CMakeLists.txt"))
            && Directory.Exists(Path.Combine(root, "recomp", "rt64")))
        {
            return Path.Combine(root, "recomp", "rt64");
        }
        return null;
    }

    private static string? FindMediaSlot(string root, List<string> files)
    {
        string? romFile = files.FirstOrDefault(f => N64RomExts.Contains(Path.GetExtension(f)));
        if (romFile is not null) return romFile;

        string? discFile = files.FirstOrDefault(f => DiscExts.Contains(Path.GetExtension(f)));
        if (discFile is not null) return discFile;

        string[] mediaDirs = ["blackbox", Path.Combine("recomp", "disc"), "iso", "rom"];
        foreach (string rel in mediaDirs)
        {
            string cand = Path.Combine(root, rel);
            if (Directory.Exists(cand)) return cand;
        }

        string? exeFile = Directory.EnumerateFiles(root).FirstOrDefault(f =>
            Path.GetExtension(f).Equals(".exe", StringComparison.OrdinalIgnoreCase));
        return exeFile;
    }

    private static string? FindProgressSlot(string root, string? decompSlot)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(decompSlot))
        {
            candidates.Add(Path.Combine(decompSlot, "docs", "progress", "summary.json"));
            candidates.Add(Path.Combine(decompSlot, "docs", "pal", "progress.json"));
            candidates.Add(Path.Combine(decompSlot, "ghidra_dump", "macro", "observer_telemetry.json"));
            candidates.Add(Path.Combine(decompSlot, "rosetta_pe_telemetry.json"));
            candidates.Add(Path.Combine(decompSlot, "readability_and_tu_report.json"));
        }
        candidates.Add(Path.Combine(root, "docs", "progress", "summary.json"));
        candidates.Add(Path.Combine(root, "docs", "pal", "progress.json"));
        candidates.Add(Path.Combine(root, "decompiled", "ghidra_dump", "macro", "observer_telemetry.json"));
        candidates.Add(Path.Combine(root, "decompiled", "rosetta_pe_telemetry.json"));
        candidates.Add(Path.Combine(root, "decompiled", "readability_and_tu_report.json"));

        return candidates.FirstOrDefault(File.Exists);
    }

    private static string? FindFirstExistingDir(params string[] paths)
        => paths.FirstOrDefault(Directory.Exists);

    private static List<string> EnumerateBoundedFiles(string root, int maxDepth)
    {
        var results = new List<string>();
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((root, 0));

        while (queue.Count > 0)
        {
            (string dir, int depth) = queue.Dequeue();
            try
            {
                results.AddRange(Directory.GetFiles(dir));
                if (depth >= maxDepth) continue;
                foreach (string sub in Directory.GetDirectories(dir))
                {
                    string name = Path.GetFileName(sub);
                    if (SkipScanDirs.Contains(name)) continue;
                    queue.Enqueue((sub, depth + 1));
                }
            }
            catch { }
        }
        return results;
    }

    private static List<string> EnumerateBoundedDirs(string root, int maxDepth)
    {
        var results = new List<string>();
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((root, 0));

        while (queue.Count > 0)
        {
            (string dir, int depth) = queue.Dequeue();
            if (depth >= maxDepth) continue;
            try
            {
                foreach (string sub in Directory.GetDirectories(dir))
                {
                    string name = Path.GetFileName(sub);
                    if (SkipScanDirs.Contains(name)) continue;
                    results.Add(sub);
                    queue.Enqueue((sub, depth + 1));
                }
            }
            catch { }
        }
        return results;
    }

    private static string? TryDetectPlatformFromSplat(List<string> files)
    {
        foreach (string f in files)
        {
            string name = Path.GetFileName(f);
            if (!name.Contains("splat", StringComparison.OrdinalIgnoreCase)
                || (!name.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)
                    && !name.EndsWith(".yml", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            try
            {
                string txt = File.ReadAllText(f);
                if (txt.Contains("platform: n64", StringComparison.OrdinalIgnoreCase)) return PlatformIds.N64;
                if (txt.Contains("platform: ps2", StringComparison.OrdinalIgnoreCase)) return PlatformIds.Ps2;
                if (txt.Contains("platform: ps1", StringComparison.OrdinalIgnoreCase)
                    || txt.Contains("platform: psx", StringComparison.OrdinalIgnoreCase)) return PlatformIds.Ps1;
            }
            catch { }
        }
        return null;
    }

    private static string? TryDetectPlatformFromAncestors(string fullRoot)
    {
        var dir = Directory.GetParent(fullRoot);
        for (int i = 0; i < 4 && dir is not null; i++, dir = dir.Parent)
        {
            string n = dir.Name;
            if (n.Equals("Nintendo 64", StringComparison.OrdinalIgnoreCase)
                || n.Equals("Nintedo 64", StringComparison.OrdinalIgnoreCase)
                || n.Equals("N64", StringComparison.OrdinalIgnoreCase)) return PlatformIds.N64;
            if (n.Equals("PlayStation 2", StringComparison.OrdinalIgnoreCase)
                || n.Equals("PS2", StringComparison.OrdinalIgnoreCase)) return PlatformIds.Ps2;
            if (n.Equals("PlayStation 1", StringComparison.OrdinalIgnoreCase)
                || n.Equals("PS1", StringComparison.OrdinalIgnoreCase)
                || n.Equals("PSX", StringComparison.OrdinalIgnoreCase)) return PlatformIds.Ps1;
            if (n.Equals("PC Games", StringComparison.OrdinalIgnoreCase)
                || n.Equals("PC", StringComparison.OrdinalIgnoreCase)) return PlatformIds.Pc;
        }
        return null;
    }

    private static bool IsPlatformFolderName(string name)
        => name.Equals("Nintendo 64", StringComparison.OrdinalIgnoreCase)
           || name.Equals("Nintedo 64", StringComparison.OrdinalIgnoreCase)
           || name.Equals("N64", StringComparison.OrdinalIgnoreCase)
           || name.Equals("PlayStation 2", StringComparison.OrdinalIgnoreCase)
           || name.Equals("PS2", StringComparison.OrdinalIgnoreCase)
           || name.Equals("PlayStation 1", StringComparison.OrdinalIgnoreCase)
           || name.Equals("PS1", StringComparison.OrdinalIgnoreCase)
           || name.Equals("PC Games", StringComparison.OrdinalIgnoreCase)
           || name.Equals("PC", StringComparison.OrdinalIgnoreCase);

    public static string? NormalizePlatformId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string t = raw.Trim().ToLowerInvariant();
        if (t is "n64" or "nintendo 64" or "nintedo 64" or "vr4300") return PlatformIds.N64;
        if (t is "ps2" or "playstation 2" or "ee" or "r5900") return PlatformIds.Ps2;
        if (t is "pc" or "win32" or "x86" or "pc games") return PlatformIds.Pc;
        if (t is "ps1" or "psx" or "playstation 1" or "r3000a") return PlatformIds.Ps1;
        if (t is "saturn" or "sega saturn" or "ss" or "sh2" or "sh-2") return PlatformIds.Saturn;
        if (t is "psp" or "playstation portable" or "allegrex") return PlatformIds.Psp;
        if (t is "psvita" or "ps vita" or "ps_vita" or "vita" or "playstation vita") return PlatformIds.PsVita;
        if (t is "wiiu" or "wii u" or "wii_u" or "nintendo wii u" or "espresso") return PlatformIds.WiiU;
        return null;
    }

    public static string DefaultModeForPlatform(string platformId)
        => string.Equals(platformId, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase) ? "mod" : "semantic";

    public static string NormalizePathKey(string path)
        => Path.GetFullPath(CrossOsPath.NormalizeSeparators(path.Trim())).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static string BuildProjectId(string platformId, string pathOrTitle)
    {
        string raw = $"{platformId}_{Path.GetFileName(pathOrTitle.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))}";
        var chars = raw.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray();
        return new string(chars).Trim('_');
    }

    private static string SanitizeFolderName(string name)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(c, '_');
        }
        return name.Trim();
    }
}
