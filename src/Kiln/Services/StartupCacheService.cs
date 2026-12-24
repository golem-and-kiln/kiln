using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DecompObserver.Models;
using DecompObserver.Platforms;

namespace DecompObserver.Services;

public sealed class GolemStartupCache
{
    public int SchemaVersion { get; set; } = 6;
    public string SavedAtUtc { get; set; } = "";
    public string HubRoot { get; set; } = "";
    public List<ResolvedProjectRecord> Records { get; set; } = [];
    public List<ReferenceLibraryEntry> ReferenceEntries { get; set; } = [];
    public List<PortBugReportItem> BugReports { get; set; } = [];
    public int BlueprintCount { get; set; }
}

public static class StartupCacheService
{
    private const int CurrentSchemaVersion = 6;

    private static readonly JsonSerializerOptions CacheJsonOptions = new()
    {
        WriteIndented = false,
        IncludeFields = true,
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    public static string GetCachePath(string golemRoot)
        => Path.Combine(golemRoot, "userdata", $"golem_startup_cache.{CrossOsPath.OsTag}.json");

    public static GolemStartupCache? TryLoad(string golemRoot, string hubRoot)
    {
        if (string.IsNullOrWhiteSpace(golemRoot) || string.IsNullOrWhiteSpace(hubRoot))
        {
            return null;
        }

        string path = GetCachePath(golemRoot);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            string json = File.ReadAllText(path, Encoding.UTF8);
            var cache = JsonSerializer.Deserialize<GolemStartupCache>(json, CacheJsonOptions);
            if (cache is null || cache.SchemaVersion != CurrentSchemaVersion || cache.Records is null)
            {
                return null;
            }

            if (!string.Equals(NormalizeRoot(cache.HubRoot), NormalizeRoot(hubRoot), StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            cache.ReferenceEntries ??= [];
            cache.BugReports = (cache.BugReports ?? [])
                .Where(r => !PortBugReportService.ShouldAutoPurge(r))
                .ToList();
            return cache;
        }
        catch
        {
            return null;
        }
    }

    public static void Save(
        string golemRoot,
        string hubRoot,
        List<ResolvedProjectRecord> records,
        List<ReferenceLibraryEntry> referenceEntries,
        List<PortBugReportItem> bugReports,
        int blueprintCount)
    {
        if (string.IsNullOrWhiteSpace(golemRoot) || string.IsNullOrWhiteSpace(hubRoot))
        {
            return;
        }

        try
        {
            string path = GetCachePath(golemRoot);
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var slimRecords = (records ?? [])
                .Select(CloneRecordForStartupCache)
                .ToList();

            var payload = new GolemStartupCache
            {
                SchemaVersion = CurrentSchemaVersion,
                SavedAtUtc = DateTime.UtcNow.ToString("O"),
                HubRoot = NormalizeRoot(hubRoot),
                Records = slimRecords,
                ReferenceEntries = referenceEntries ?? [],
                BugReports = bugReports ?? [],
                BlueprintCount = blueprintCount
            };

            string json = JsonSerializer.Serialize(payload, CacheJsonOptions);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, json, Encoding.UTF8);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
        }
    }

    public static Dictionary<string, IReadOnlyList<GameCanvasSnapshot>> BuildByPlatformMap(
        IReadOnlyList<IPlatformProvider> providers,
        IReadOnlyList<ResolvedProjectRecord> records)
    {
        var result = new Dictionary<string, IReadOnlyList<GameCanvasSnapshot>>(StringComparer.OrdinalIgnoreCase);
        var grouped = new Dictionary<string, List<GameCanvasSnapshot>>(StringComparer.OrdinalIgnoreCase);

        foreach (IPlatformProvider p in providers)
        {
            grouped[p.Id] = [];
        }

        foreach (ResolvedProjectRecord rec in records)
        {
            if (rec?.Snapshot is null || string.IsNullOrWhiteSpace(rec.Platform))
            {
                continue;
            }

            if (!grouped.TryGetValue(rec.Platform, out List<GameCanvasSnapshot>? list))
            {
                list = [];
                grouped[rec.Platform] = list;
            }

            list.Add(rec.Snapshot);
        }

        foreach (var kv in grouped)
        {
            result[kv.Key] = kv.Value;
        }

        return result;
    }

    public static void RunSelfTest()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"golem_startup_cache_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var records = new List<ResolvedProjectRecord>
            {
                new()
                {
                    Id = "n64-test",
                    Title = "Test Game",
                    Platform = PlatformIds.N64,
                    RootPath = Path.Combine(tempRoot, "semantic", "Test Game"),
                    Snapshot = new GameCanvasSnapshot
                    {
                        PlatformId = PlatformIds.N64,
                        Title = "Test Game",
                        PrimaryPctLabel = "95.0%",
                        Units =
                        [
                            new UnitRow { Name = "src/main.c", SizeBytes = 1024 }
                        ]
                    }
                }
            };
            var refs = new List<ReferenceLibraryEntry>
            {
                new()
                {
                    Title = "sm64",
                    Platform = PlatformIds.N64,
                    Category = "decomp",
                    Path = Path.Combine(tempRoot, "reference_library", "sm64"),
                    SourceFileCount = 42,
                    SizeBytes = 123456
                }
            };
            var bugs = new List<PortBugReportItem>
            {
                new()
                {
                    Id = "br-test-1",
                    GameTitle = "Test Game",
                    Platform = PlatformIds.N64,
                    SystemEntries = [("Renderer", "Vulkan"), ("FPU", "FR=1")]
                }
            };

            Save(tempRoot, tempRoot, records, refs, bugs, blueprintCount: 3);
            GolemStartupCache? loaded = TryLoad(tempRoot, tempRoot);
            if (loaded is null
                || loaded.SchemaVersion != CurrentSchemaVersion
                || loaded.BlueprintCount != 3
                || loaded.Records.Count != 1
                || loaded.Records[0].Title != "Test Game"
                || loaded.Records[0].Snapshot.PrimaryPctLabel != "95.0%"
                || loaded.Records[0].Snapshot.Units.Count != 0
                || records[0].Snapshot.Units.Count != 1
                || loaded.ReferenceEntries.Count != 1
                || loaded.ReferenceEntries[0].SourceFileCount != 42
                || loaded.BugReports.Count != 1
                || loaded.BugReports[0].SystemEntries.Count != 2
                || loaded.BugReports[0].SystemEntries[1].Label != "FPU"
                || loaded.BugReports[0].SystemEntries[1].Value != "FR=1")
            {
                throw new InvalidOperationException("StartupCacheService round-trip verification failed.");
            }

            if (TryLoad(tempRoot, Path.Combine(tempRoot, "other_hub")) is not null)
            {
                throw new InvalidOperationException("StartupCacheService must reject mismatched hubRoot.");
            }

            // Force mismatch against saved HubRoot on same directory path by rewriting mismatched HubRoot
            string wrongJson = JsonSerializer.Serialize(new GolemStartupCache
            {
                SchemaVersion = CurrentSchemaVersion,
                HubRoot = Path.Combine(tempRoot, "different"),
                Records = records
            }, CacheJsonOptions);
            File.WriteAllText(GetCachePath(tempRoot), wrongJson, Encoding.UTF8);
            if (TryLoad(tempRoot, tempRoot) is not null)
            {
                throw new InvalidOperationException("StartupCacheService TryLoad must return null when HubRoot mismatches.");
            }
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static ResolvedProjectRecord CloneRecordForStartupCache(ResolvedProjectRecord src)
    {
        GameCanvasSnapshot? snap = src.Snapshot;
        GameCanvasSnapshot slimSnap = snap is null
            ? new GameCanvasSnapshot()
            : new GameCanvasSnapshot
            {
                PlatformId = snap.PlatformId,
                Title = snap.Title,
                Subtitle = snap.Subtitle,
                TotalCodeBytes = snap.TotalCodeBytes,
                IsCodeSizeEstimated = snap.IsCodeSizeEstimated,
                CodeSizeEstimateNote = snap.CodeSizeEstimateNote,
                Appraisal = snap.Appraisal?.Clone(),
                StatusBadge = snap.StatusBadge,
                StatusAccentHex = snap.StatusAccentHex,
                DataSourceNote = snap.DataSourceNote,
                GameDir = snap.GameDir,
                DecompDir = snap.DecompDir,
                RecompDir = snap.RecompDir,
                ManifestPath = snap.ManifestPath,
                ProjectSource = snap.ProjectSource,
                IsRomDisconnected = snap.IsRomDisconnected,
                IsRomCopied = snap.IsRomCopied,
                RomFilePath = snap.RomFilePath,
                RomSourceFolder = snap.RomSourceFolder,
                PcInstallDir = snap.PcInstallDir,
                SemanticDir = snap.SemanticDir,
                PcPortDir = snap.PcPortDir,
                ActionTag = snap.ActionTag,
                ActionLabel = snap.ActionLabel,
                DropdownPctLabel = snap.DropdownPctLabel,
                DropdownPctHex = snap.DropdownPctHex,
                PrimaryPctLabel = snap.PrimaryPctLabel,
                PrimaryPctHex = snap.PrimaryPctHex,
                SecondaryPctLabel = snap.SecondaryPctLabel,
                SecondaryPctHex = snap.SecondaryPctHex,
                PortReport = snap.PortReport,
                PlatformStrip = snap.PlatformStrip,
                PipelineSteps = snap.PipelineSteps,
                HeroCards = snap.HeroCards,
                Categories = snap.Categories,
                ReadabilityRows = snap.ReadabilityRows,
                DebtPills = snap.DebtPills,
                Units = []
            };

        return new ResolvedProjectRecord
        {
            Id = src.Id,
            Title = src.Title,
            Platform = src.Platform,
            RootPath = src.RootPath,
            Mode = src.Mode,
            Source = src.Source,
            IsRomManaged = src.IsRomManaged,
            IsRomCopied = src.IsRomCopied,
            IsRomDisconnected = src.IsRomDisconnected,
            RomFilePath = src.RomFilePath,
            RomSourceFolder = src.RomSourceFolder,
            PcInstallDir = src.PcInstallDir,
            SemanticDir = src.SemanticDir,
            PcPortDir = src.PcPortDir,
            ManifestPath = src.ManifestPath,
            WriteLocalManifest = src.WriteLocalManifest,
            Slots = src.Slots,
            SlotStatus = src.SlotStatus,
            Snapshot = slimSnap
        };
    }

    private static string NormalizeRoot(string path)
        => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
