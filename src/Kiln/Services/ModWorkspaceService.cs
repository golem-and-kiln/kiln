using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DecompObserver.Models;
using Microsoft.Win32.SafeHandles;

namespace DecompObserver.Services;

/// <summary>
/// Deterministic per-game modding manager: folder inspection, scaffolding/adoption,
/// fast NTFS-aware live diffing, content-addressed deduplicated snapshots, rollback,
/// consolidation, clean delta ZIP export, inline text editing, and Godot-style tunables.
/// </summary>
public static class ModWorkspaceService
{
    public const string ManifestFileName = ".golem_mod.json";
    public const string TunablesFileName = "tunables.json";
    public const string SnapshotsDirName = "snapshots";
    public const string ObjectsDirName = "objects";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static readonly HashSet<string> EditableTextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cfg", ".ini", ".lua", ".json", ".txt", ".md", ".h", ".hpp", ".c", ".cpp",
        ".cc", ".xml", ".yaml", ".yml", ".ps1", ".bat", ".cmd", ".toml", ".csv",
        ".hlsl", ".glsl", ".fx", ".def", ".cmake"
    };

    private static readonly HashSet<string> SkippedExportExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdb", ".bak", ".sav", ".log", ".tmp", ".ilk", ".obj", ".o", ".tlog"
    };

    private static readonly string[] VanillaDirNames = ["Vanilla", "vanilla", "vanilla game", "vanilla_game"];
    private static readonly string[] ModdedDirNames = ["Modded", "modded", "modded game", "modded_game"];
    private static readonly string[] WorkshopDirNames = ["workshop", "utilities", "mods_src"];
    private static readonly string[] DecompDirNames = ["decomp", "decompiled", "decompilation"];

    private static readonly string[] PatcherExtensions =
    [
        ".xdelta", ".bps", ".ips", ".ups", ".ppf", ".vcdiff", ".patch"
    ];

    #region Win32 NTFS P/Invoke

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out ByHandleFileInformation lpFileInformation);

    public static bool AreOnSameNtfsVolume(string pathA, string pathB)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            string? rootA = Path.GetPathRoot(Path.GetFullPath(pathA));
            string? rootB = Path.GetPathRoot(Path.GetFullPath(pathB));
            if (string.IsNullOrWhiteSpace(rootA) || string.IsNullOrWhiteSpace(rootB)) return false;
            if (!string.Equals(rootA, rootB, StringComparison.OrdinalIgnoreCase)) return false;
            var di = new DriveInfo(rootA);
            return string.Equals(di.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryGetNtfsFileId(string filePath, out ulong volumeAndFileId, out uint volumeSerial)
    {
        volumeAndFileId = 0;
        volumeSerial = 0;
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using FileStream fs = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (!GetFileInformationByHandle(fs.SafeFileHandle, out ByHandleFileInformation info))
            {
                return false;
            }
            volumeSerial = info.VolumeSerialNumber;
            volumeAndFileId = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryCreateHardLink(string destinationFile, string existingSourceFile)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            return CreateHardLinkW(destinationFile, existingSourceFile, IntPtr.Zero);
        }
        catch
        {
            return false;
        }
    }

    #endregion

    #region Folder Inspection & Bulk Discovery

    public static ModFolderInspection InspectModFolder(string folderPath)
    {
        string fullRoot = Path.GetFullPath(folderPath.Trim().Trim('"'));
        if (!Directory.Exists(fullRoot))
        {
            throw new DirectoryNotFoundException($"Folder does not exist: {fullRoot}");
        }

        string title = Path.GetFileName(fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(title)) title = fullRoot;

        bool ntfsCapable = AreOnSameNtfsVolume(fullRoot, fullRoot);

        GolemModManifest? manifest = TryReadModManifest(fullRoot);
        if (manifest is not null)
        {
            string vanilla = ResolveManifestOrDefault(fullRoot, manifest.VanillaPath, "Vanilla");
            string modded = ResolveManifestOrDefault(fullRoot, manifest.ModdedPath, "Modded");
            string workshop = ResolveManifestOrDefault(fullRoot, manifest.WorkshopPath, "workshop");
            string? decomp = string.IsNullOrWhiteSpace(manifest.DecompPath)
                ? null
                : ResolveManifestOrDefault(fullRoot, manifest.DecompPath, "decomp");
            return new ModFolderInspection
            {
                RootPath = fullRoot,
                LayoutKind = ModFolderLayoutKind.GolemManifest,
                SuggestedTitle = string.IsNullOrWhiteSpace(manifest.Title) ? title : manifest.Title,
                SuggestedOrigin = string.IsNullOrWhiteSpace(manifest.Origin) ? ModOriginIds.Pc : manifest.Origin,
                SuggestedPlatform = string.IsNullOrWhiteSpace(manifest.Platform) ? PlatformIds.Pc : manifest.Platform,
                DetectedVanillaPath = vanilla,
                DetectedModdedPath = modded,
                DetectedWorkshopPath = workshop,
                DetectedDecompPath = decomp,
                DetectedExeRelative = manifest.ExeRelativePath,
                ExistingManifest = manifest,
                Notes = [$"Loaded existing {ManifestFileName}"],
                IsNtfsSameVolumeCapable = Directory.Exists(vanilla)
                    ? AreOnSameNtfsVolume(vanilla, fullRoot)
                    : ntfsCapable
            };
        }

        string? detectedVanilla = FindFirstChildDir(fullRoot, VanillaDirNames);
        string? detectedModded = FindFirstChildDir(fullRoot, ModdedDirNames);
        string? detectedWorkshop = FindFirstChildDir(fullRoot, WorkshopDirNames);
        string? detectedDecomp = FindDecompChildDir(fullRoot);

        if (detectedVanilla is not null || detectedModded is not null)
        {
            string exeSearchDir = detectedModded ?? detectedVanilla ?? fullRoot;
            string? exeRel = TryFindRecommendedExeRelative(exeSearchDir, title);
            var notes = new List<string>();
            if (detectedVanilla is not null) notes.Add($"Found baseline folder '{Path.GetFileName(detectedVanilla)}'");
            if (detectedModded is not null) notes.Add($"Found playable folder '{Path.GetFileName(detectedModded)}'");
            if (detectedWorkshop is not null) notes.Add($"Found workshop/tools folder '{Path.GetFileName(detectedWorkshop)}'");
            if (detectedDecomp is not null) notes.Add($"Found decomp folder '{Path.GetFileName(detectedDecomp)}'");

            string origin = DetectOriginHint(fullRoot, detectedDecomp);
            return new ModFolderInspection
            {
                RootPath = fullRoot,
                LayoutKind = ModFolderLayoutKind.StructuredExisting,
                SuggestedTitle = title,
                SuggestedOrigin = origin,
                SuggestedPlatform = PlatformIds.Pc,
                DetectedVanillaPath = detectedVanilla,
                DetectedModdedPath = detectedModded,
                DetectedWorkshopPath = detectedWorkshop ?? Path.Combine(fullRoot, "workshop"),
                DetectedDecompPath = detectedDecomp,
                DetectedExeRelative = exeRel,
                Notes = notes,
                IsNtfsSameVolumeCapable = ntfsCapable
            };
        }

        // Check if parent folder is a collection (2+ child game folders with Vanilla/Modded or EXEs)
        var subGames = new List<string>();
        try
        {
            foreach (string child in Directory.GetDirectories(fullRoot).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                string childName = Path.GetFileName(child);
                if (childName.StartsWith(".", StringComparison.Ordinal)
                    || childName.Equals("backups", StringComparison.OrdinalIgnoreCase)
                    || childName.Equals("sources", StringComparison.OrdinalIgnoreCase)
                    || childName.Equals("docs", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                bool childStructured = FindFirstChildDir(child, VanillaDirNames) is not null
                    || FindFirstChildDir(child, ModdedDirNames) is not null
                    || TryReadModManifest(child) is not null;
                bool childHasExe = Directory.EnumerateFiles(child, "*.exe", SearchOption.TopDirectoryOnly).Any();
                if (childStructured || childHasExe)
                {
                    subGames.Add(child);
                }
            }
        }
        catch { }

        if (subGames.Count >= 2)
        {
            return new ModFolderInspection
            {
                RootPath = fullRoot,
                LayoutKind = ModFolderLayoutKind.CollectionParent,
                SuggestedTitle = title,
                SuggestedOrigin = ModOriginIds.Collection,
                SuggestedPlatform = PlatformIds.Pc,
                DetectedWorkshopPath = Path.Combine(fullRoot, "workshop"),
                SubGameFolders = subGames,
                Notes = [$"Detected multi-game collection containing {subGames.Count} game folders"],
                IsNtfsSameVolumeCapable = ntfsCapable
            };
        }

        // Check raw retail install (.exe in root or bin/bin32/bin64)
        string? rawExe = TryFindRecommendedExeRelative(fullRoot, title);
        if (!string.IsNullOrWhiteSpace(rawExe))
        {
            return new ModFolderInspection
            {
                RootPath = fullRoot,
                LayoutKind = ModFolderLayoutKind.RawInstall,
                SuggestedTitle = title,
                SuggestedOrigin = ModOriginIds.Pc,
                SuggestedPlatform = PlatformIds.Pc,
                DetectedVanillaPath = fullRoot,
                DetectedModdedPath = Path.Combine(fullRoot, "Modded"),
                DetectedWorkshopPath = Path.Combine(fullRoot, "workshop"),
                DetectedDecompPath = detectedDecomp,
                DetectedExeRelative = rawExe,
                Notes = [$"Detected raw PC game install (main exe: {rawExe})"],
                IsNtfsSameVolumeCapable = ntfsCapable
            };
        }

        // Check patcher/installer folder
        bool looksLikePatcher = false;
        try
        {
            looksLikePatcher = Directory.EnumerateFiles(fullRoot, "*.*", SearchOption.AllDirectories)
                .Take(200)
                .Any(f => PatcherExtensions.Contains(Path.GetExtension(f))
                    || Path.GetFileName(f).Contains("patch", StringComparison.OrdinalIgnoreCase));
        }
        catch { }

        return new ModFolderInspection
        {
            RootPath = fullRoot,
            LayoutKind = looksLikePatcher ? ModFolderLayoutKind.PatcherFolder : ModFolderLayoutKind.EmptyOrUnknown,
            SuggestedTitle = title,
            SuggestedOrigin = looksLikePatcher ? ModOriginIds.Patcher : ModOriginIds.Pc,
            SuggestedPlatform = PlatformIds.Pc,
            DetectedWorkshopPath = Path.Combine(fullRoot, "workshop"),
            DetectedDecompPath = detectedDecomp,
            Notes = [looksLikePatcher
                ? "Detected standalone patcher / delta package folder"
                : "No Vanilla/Modded layout or executable detected yet"],
            IsNtfsSameVolumeCapable = ntfsCapable
        };
    }

    public static List<ModScanCandidate> ScanFolderForModCandidates(
        string parentFolderPath,
        IReadOnlyList<ModProjectEntry> alreadyConnected)
    {
        string fullRoot = Path.GetFullPath(parentFolderPath.Trim().Trim('"'));
        if (!Directory.Exists(fullRoot))
        {
            throw new DirectoryNotFoundException($"Folder does not exist: {fullRoot}");
        }

        var connectedKeys = new HashSet<string>(
            alreadyConnected
                .Where(m => !string.IsNullOrWhiteSpace(m.WorkspaceRoot))
                .Select(m => WorkspaceRegistryService.NormalizePathKey(m.WorkspaceRoot)),
            StringComparer.OrdinalIgnoreCase);

        var candidates = new List<ModScanCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddCandidate(string dir)
        {
            string key = WorkspaceRegistryService.NormalizePathKey(dir);
            if (!seen.Add(key)) return;
            try
            {
                ModFolderInspection insp = InspectModFolder(dir);
                if (insp.LayoutKind == ModFolderLayoutKind.EmptyOrUnknown)
                {
                    return;
                }
                candidates.Add(new ModScanCandidate
                {
                    FolderPath = dir,
                    Title = insp.SuggestedTitle,
                    Origin = insp.SuggestedOrigin,
                    LayoutKind = insp.LayoutKind,
                    AlreadyConnected = connectedKeys.Contains(key),
                    Inspection = insp
                });

                if (insp.LayoutKind == ModFolderLayoutKind.CollectionParent)
                {
                    foreach (string sub in insp.SubGameFolders)
                    {
                        TryAddCandidate(sub);
                    }
                }
            }
            catch { }
        }

        try
        {
            foreach (string child in Directory.GetDirectories(fullRoot).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                string name = Path.GetFileName(child);
                if (name.StartsWith(".", StringComparison.Ordinal) || name.Equals("backups", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (name.Equals("_mod storage", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("mod storage", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (string sub in Directory.GetDirectories(child).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                    {
                        TryAddCandidate(sub);
                    }
                    continue;
                }
                TryAddCandidate(child);
            }
        }
        catch { }

        return candidates.OrderBy(c => c.Title, StringComparer.OrdinalIgnoreCase).ToList();
    }

    #endregion

    #region Connect / Prepare / CRUD

    public static ModProjectEntry ConnectOrPrepareModProject(
        WorkspaceRegistryService registry,
        ModPrepareRequest request,
        Action<double>? onProgress = null)
    {
        if (string.IsNullOrWhiteSpace(request.Title))
        {
            throw new ArgumentException("Project title is required.", nameof(request));
        }

        void Report(double pct) => onProgress?.Invoke(Math.Clamp(pct, 0.0, 100.0));
        Report(0);

        string title = request.Title.Trim();
        string sourceFolder = string.IsNullOrWhiteSpace(request.SourceFolderPath)
            ? request.DestinationWorkspaceRoot
            : request.SourceFolderPath;
        if (string.IsNullOrWhiteSpace(sourceFolder))
        {
            throw new ArgumentException("Source or workspace folder path is required.", nameof(request));
        }
        sourceFolder = Path.GetFullPath(sourceFolder.Trim().Trim('"'));

        string workspaceRoot = string.IsNullOrWhiteSpace(request.DestinationWorkspaceRoot)
            ? sourceFolder
            : Path.GetFullPath(request.DestinationWorkspaceRoot.Trim().Trim('"'));

        string vanillaPath;
        string moddedPath;
        string workshopPath = string.IsNullOrWhiteSpace(request.WorkshopPathOverride)
            ? Path.Combine(workspaceRoot, "workshop")
            : Path.GetFullPath(request.WorkshopPathOverride.Trim().Trim('"'));
        string? decompPath = string.IsNullOrWhiteSpace(request.DecompPathOverride)
            ? null
            : Path.GetFullPath(request.DecompPathOverride.Trim().Trim('"'));

        bool useHardlinks = request.UseHardlinks;

        switch (request.SetupMode)
        {
            case ModSetupMode.AdoptExisting:
            {
                Report(15);
                Directory.CreateDirectory(workspaceRoot);
                ModFolderInspection insp = Directory.Exists(workspaceRoot)
                    ? InspectModFolder(workspaceRoot)
                    : new ModFolderInspection { RootPath = workspaceRoot };

                vanillaPath = !string.IsNullOrWhiteSpace(request.VanillaPathOverride)
                    ? Path.GetFullPath(request.VanillaPathOverride.Trim().Trim('"'))
                    : (insp.DetectedVanillaPath ?? Path.Combine(workspaceRoot, "Vanilla"));
                moddedPath = !string.IsNullOrWhiteSpace(request.ModdedPathOverride)
                    ? Path.GetFullPath(request.ModdedPathOverride.Trim().Trim('"'))
                    : (insp.DetectedModdedPath ?? Path.Combine(workspaceRoot, "Modded"));
                if (string.IsNullOrWhiteSpace(request.WorkshopPathOverride) && insp.DetectedWorkshopPath is not null)
                {
                    workshopPath = insp.DetectedWorkshopPath;
                }
                decompPath ??= insp.DetectedDecompPath;

                if (request.CreateWorkshopDirs)
                {
                    EnsureWorkshopScaffold(workshopPath);
                }
                Report(55);
                Report(85);
                break;
            }

            case ModSetupMode.SeparateWorkspaceExternalVanilla:
            {
                vanillaPath = !string.IsNullOrWhiteSpace(request.VanillaPathOverride)
                    ? Path.GetFullPath(request.VanillaPathOverride.Trim().Trim('"'))
                    : sourceFolder;
                if (!Directory.Exists(vanillaPath))
                {
                    throw new DirectoryNotFoundException($"Vanilla baseline folder does not exist: {vanillaPath}");
                }

                Directory.CreateDirectory(workspaceRoot);
                moddedPath = !string.IsNullOrWhiteSpace(request.ModdedPathOverride)
                    ? Path.GetFullPath(request.ModdedPathOverride.Trim().Trim('"'))
                    : Path.Combine(workspaceRoot, "Modded");

                if (useHardlinks && !AreOnSameNtfsVolume(vanillaPath, moddedPath))
                {
                    useHardlinks = false;
                }

                EnsureWorkshopScaffold(workshopPath);
                Report(5);
                if (!Directory.Exists(moddedPath) || !Directory.EnumerateFileSystemEntries(moddedPath).Any())
                {
                    PopulateModdedFromVanilla(vanillaPath, moddedPath, useHardlinks, markVanillaReadOnly: false, onProgress, 5.0, 92.0);
                }
                else
                {
                    Report(92);
                }
                break;
            }

            case ModSetupMode.WrapInPlace:
            {
                Directory.CreateDirectory(workspaceRoot);
                vanillaPath = Path.Combine(workspaceRoot, "Vanilla");
                moddedPath = Path.Combine(workspaceRoot, "Modded");

                if (!Directory.Exists(vanillaPath))
                {
                    Report(2);
                    Directory.CreateDirectory(vanillaPath);
                    MoveRetailFilesIntoVanillaSubdir(workspaceRoot, vanillaPath);
                    Report(5);
                }

                if (useHardlinks && !AreOnSameNtfsVolume(vanillaPath, moddedPath))
                {
                    useHardlinks = false;
                }

                EnsureWorkshopScaffold(workshopPath);
                if (!Directory.Exists(moddedPath) || !Directory.EnumerateFileSystemEntries(moddedPath).Any())
                {
                    PopulateModdedFromVanilla(vanillaPath, moddedPath, useHardlinks, markVanillaReadOnly: useHardlinks, onProgress, 5.0, 92.0);
                }
                else
                {
                    Report(92);
                }
                break;
            }

            case ModSetupMode.RegisterStandalone:
            default:
            {
                Directory.CreateDirectory(workspaceRoot);
                vanillaPath = !string.IsNullOrWhiteSpace(request.VanillaPathOverride)
                    ? Path.GetFullPath(request.VanillaPathOverride.Trim().Trim('"'))
                    : workspaceRoot;
                moddedPath = !string.IsNullOrWhiteSpace(request.ModdedPathOverride)
                    ? Path.GetFullPath(request.ModdedPathOverride.Trim().Trim('"'))
                    : workspaceRoot;
                if (request.CreateWorkshopDirs)
                {
                    EnsureWorkshopScaffold(workshopPath);
                }
                Report(50);
                Report(85);
                break;
            }
        }

        string? exeRel = null;
        if (!string.IsNullOrWhiteSpace(request.ExeRelativeOverride))
        {
            exeRel = NormalizeRelPath(request.ExeRelativeOverride);
        }
        if (string.IsNullOrWhiteSpace(exeRel) && !string.IsNullOrWhiteSpace(decompPath))
        {
            string? semanticDir = Directory.GetParent(decompPath)?.FullName;
            PcIntakeManifest? intake = !string.IsNullOrWhiteSpace(semanticDir)
                ? PcGameDeployService.TryReadIntakeManifest(semanticDir)
                : null;
            string? intakeLaunch = intake?.LaunchExeRelative;
            if (!string.IsNullOrWhiteSpace(intakeLaunch))
            {
                string norm = NormalizeRelPath(intakeLaunch);
                string relOs = norm.Replace('/', Path.DirectorySeparatorChar);
                if ((Directory.Exists(moddedPath) && File.Exists(Path.Combine(moddedPath, relOs)))
                    || (Directory.Exists(vanillaPath) && File.Exists(Path.Combine(vanillaPath, relOs))))
                {
                    exeRel = norm;
                }
            }
        }
        if (string.IsNullOrWhiteSpace(exeRel))
        {
            exeRel = Directory.Exists(moddedPath)
                ? TryFindRecommendedExeRelative(moddedPath, title)
                : (Directory.Exists(vanillaPath) ? TryFindRecommendedExeRelative(vanillaPath, title) : null);
        }

        string id = BuildModId(title, workspaceRoot);
        GolemWorkspaceConfig cfg = registry.LoadConfig();
        ModProjectEntry? existing = cfg.ModProjects.FirstOrDefault(m =>
            string.Equals(WorkspaceRegistryService.NormalizePathKey(m.WorkspaceRoot),
                WorkspaceRegistryService.NormalizePathKey(workspaceRoot),
                StringComparison.OrdinalIgnoreCase)
            || string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));

        string nowUtc = DateTime.UtcNow.ToString("O");
        ModProjectEntry entry = existing ?? new ModProjectEntry { Id = id, AddedAtUtc = nowUtc };
        entry.Title = title;
        entry.Origin = string.IsNullOrWhiteSpace(request.Origin) ? ModOriginIds.Pc : request.Origin.Trim().ToLowerInvariant();
        entry.Platform = string.IsNullOrWhiteSpace(request.Platform) ? PlatformIds.Pc : request.Platform.Trim().ToLowerInvariant();
        entry.Status = string.IsNullOrWhiteSpace(request.Status) ? ModStatusIds.Active : request.Status.Trim().ToLowerInvariant();
        entry.HoldNote = string.IsNullOrWhiteSpace(request.HoldNote) ? null : request.HoldNote.Trim();
        entry.Tags = NormalizeTags(request.Tags);
        entry.CollectionId = string.IsNullOrWhiteSpace(request.CollectionId) ? null : request.CollectionId.Trim();
        entry.WorkspaceRoot = workspaceRoot;
        entry.VanillaPath = vanillaPath;
        entry.ModdedPath = moddedPath;
        entry.WorkshopPath = workshopPath;
        string? refSdkPath = string.IsNullOrWhiteSpace(request.ReferenceSdkPath)
            ? null
            : Path.GetFullPath(request.ReferenceSdkPath.Trim().Trim('"'));
        decompPath ??= refSdkPath;

        entry.DecompPath = decompPath;
        entry.ExeRelativePath = exeRel;
        entry.UseHardlinks = useHardlinks;
        entry.SourceProjectTitle = string.IsNullOrWhiteSpace(request.SourceProjectTitle)
            ? entry.SourceProjectTitle
            : request.SourceProjectTitle.Trim();
        entry.CommunityPortId = string.IsNullOrWhiteSpace(request.CommunityPortId)
            ? entry.CommunityPortId
            : request.CommunityPortId.Trim();
        entry.ModApproach = string.IsNullOrWhiteSpace(request.ModApproach)
            ? entry.ModApproach
            : request.ModApproach.Trim().ToLowerInvariant();
        entry.UpstreamPortUrl = string.IsNullOrWhiteSpace(request.UpstreamPortUrl)
            ? entry.UpstreamPortUrl
            : request.UpstreamPortUrl.Trim();
        entry.PortSourcePath = string.IsNullOrWhiteSpace(request.PortSourcePath)
            ? entry.PortSourcePath
            : Path.GetFullPath(request.PortSourcePath.Trim().Trim('"'));
        entry.ReferenceSdkPath = refSdkPath ?? entry.ReferenceSdkPath;
        GolemModManifest? existingManifest = TryReadModManifest(workspaceRoot);
        if (existingManifest is not null)
        {
            if (string.IsNullOrWhiteSpace(entry.ModOverview) && !string.IsNullOrWhiteSpace(existingManifest.ModOverview))
            {
                entry.ModOverview = existingManifest.ModOverview.Trim();
            }
            if (entry.BlueprintIds.Count == 0 && existingManifest.BlueprintIds.Count > 0)
            {
                entry.BlueprintIds = NormalizeBlueprintIds(existingManifest.BlueprintIds);
            }
            if (entry.CustomScopeNotes.Count == 0 && existingManifest.CustomScopeNotes.Count > 0)
            {
                entry.CustomScopeNotes = NormalizeScopeNotes(existingManifest.CustomScopeNotes);
            }
        }
        entry.BlueprintIds = NormalizeBlueprintIds(entry.BlueprintIds);
        entry.CustomScopeNotes = NormalizeScopeNotes(entry.CustomScopeNotes);
        if (entry.PreservePaths.Count == 0)
        {
            entry.PreservePaths = ModProjectEntry.CreateDefaultPreservePaths();
        }
        entry.UpdatedAtUtc = nowUtc;

        if (existing is null)
        {
            cfg.ModProjects.Add(entry);
        }

        string? parentDir = Directory.GetParent(workspaceRoot)?.FullName;
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            cfg.LastModParentFolder = parentDir;
        }
        Report(95);
        registry.SaveConfig(cfg);

        WriteModManifest(entry);

        if (string.Equals(entry.Origin, ModOriginIds.CommunitySdkMod, StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry.ModApproach, ModApproachIds.SdkNative, StringComparison.OrdinalIgnoreCase))
        {
            CommunityPortService.EnsureSdkWorkspaceFiles(entry, request.InitialContract);
        }
        else if (string.Equals(entry.Origin, ModOriginIds.CommunityRecompMod, StringComparison.OrdinalIgnoreCase)
            || entry.ModApproach is ModApproachIds.SourceFork or ModApproachIds.BinaryOverride)
        {
            CommunityPortService.EnsureTargetedRePlanDoc(entry);
        }

        string agentsMdPath = Path.Combine(workspaceRoot, "AGENTS.md");
        if (!File.Exists(agentsMdPath))
        {
            WriteModAgentsMd(entry, registry.GolemRoot);
        }

        Report(100);
        return entry;
    }

    public static ModProjectEntry SaveModProject(WorkspaceRegistryService registry, ModProjectEntry updated)
    {
        GolemWorkspaceConfig cfg = registry.LoadConfig();
        int idx = cfg.ModProjects.FindIndex(m => string.Equals(m.Id, updated.Id, StringComparison.OrdinalIgnoreCase));
        updated.ModOverview = string.IsNullOrWhiteSpace(updated.ModOverview) ? null : updated.ModOverview.Trim();
        updated.BlueprintIds = NormalizeBlueprintIds(updated.BlueprintIds);
        updated.CustomScopeNotes = NormalizeScopeNotes(updated.CustomScopeNotes);
        updated.Tags = NormalizeTags(updated.Tags);
        updated.UpdatedAtUtc = DateTime.UtcNow.ToString("O");
        if (idx >= 0)
        {
            cfg.ModProjects[idx] = updated;
        }
        else
        {
            cfg.ModProjects.Add(updated);
        }
        registry.SaveConfig(cfg);
        if (Directory.Exists(updated.WorkspaceRoot))
        {
            WriteModManifest(updated);
        }
        return updated;
    }

    public static bool RemoveModProject(WorkspaceRegistryService registry, string modId)
    {
        GolemWorkspaceConfig cfg = registry.LoadConfig();
        int removed = cfg.ModProjects.RemoveAll(m => string.Equals(m.Id, modId, StringComparison.OrdinalIgnoreCase));
        if (removed > 0)
        {
            registry.SaveConfig(cfg);
            return true;
        }
        return false;
    }

    public static GolemModManifest? TryReadModManifest(string workspaceRoot)
    {
        string path = Path.Combine(workspaceRoot, ManifestFileName);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<GolemModManifest>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    public static void WriteModManifest(ModProjectEntry entry)
    {
        Directory.CreateDirectory(entry.WorkspaceRoot);
        var manifest = new GolemModManifest
        {
            SchemaVersion = 1,
            Id = entry.Id,
            Title = entry.Title,
            Origin = entry.Origin,
            Platform = entry.Platform,
            Status = entry.Status,
            HoldNote = entry.HoldNote,
            ModOverview = entry.ModOverview,
            BlueprintIds = NormalizeBlueprintIds(entry.BlueprintIds),
            CustomScopeNotes = NormalizeScopeNotes(entry.CustomScopeNotes),
            Tags = entry.Tags,
            CollectionId = entry.CollectionId,
            VanillaPath = ToPortablePath(entry.WorkspaceRoot, entry.VanillaPath),
            ModdedPath = ToPortablePath(entry.WorkspaceRoot, entry.ModdedPath),
            WorkshopPath = ToPortablePath(entry.WorkspaceRoot, entry.WorkshopPath),
            DecompPath = string.IsNullOrWhiteSpace(entry.DecompPath)
                ? null
                : ToPortablePath(entry.WorkspaceRoot, entry.DecompPath),
            ExeRelativePath = entry.ExeRelativePath,
            UseHardlinks = entry.UseHardlinks,
            PreservePaths = entry.PreservePaths,
            FavoriteFiles = entry.FavoriteFiles,
            SourceProjectTitle = entry.SourceProjectTitle,
            CommunityPortId = entry.CommunityPortId,
            ModApproach = entry.ModApproach,
            UpstreamPortUrl = entry.UpstreamPortUrl,
            PortSourcePath = string.IsNullOrWhiteSpace(entry.PortSourcePath)
                ? null
                : ToPortablePath(entry.WorkspaceRoot, entry.PortSourcePath),
            ReferenceSdkPath = string.IsNullOrWhiteSpace(entry.ReferenceSdkPath)
                ? null
                : ToPortablePath(entry.WorkspaceRoot, entry.ReferenceSdkPath),
            UpdatedAtUtc = DateTime.UtcNow.ToString("O")
        };

        string path = Path.Combine(entry.WorkspaceRoot, ManifestFileName);
        WriteJsonAtomic(path, manifest);
    }

    public static void WriteModAgentsMd(ModProjectEntry entry, string golemRoot)
    {
        Directory.CreateDirectory(entry.WorkspaceRoot);
        string golemExe = Path.Combine(golemRoot, "Golem.exe");
        string decompLine = !string.IsNullOrWhiteSpace(entry.DecompPath)
            ? $"- **Decomp Intelligence (`READ-ONLY`):** `{entry.DecompPath}`\n"
            : "";

        string md = $"""
            # {entry.Title} — Golem Mod Workspace

            Managed by **Golem** (`{ManifestFileName}`).

            ## Folder Contract
            - **Vanilla (`READ-ONLY`):** `{entry.VanillaPath}` — untouched baseline; never edit files directly inside Vanilla.
            - **Modded (`LIVE PLAYABLE`):** `{entry.ModdedPath}` — active modded build where edits are tested and played. Keep saves/configs in `User Data/` (excluded from Golem diffs & exports).
            - **Workshop (`SOURCE & TOOLS`):** `{entry.WorkshopPath}` — C++ hooks/port forks (`src/`), bespoke scripts (`tools/`), notes (`docs/`), deduplicated backups (`snapshots/`), and inspector values (`tunables.json`).
            {decompLine}
            ## Golem CLI Helpers
            ```powershell
            "{golemExe}" --mod-status "{entry.Title}"
            "{golemExe}" --mod-snapshot "{entry.Title}" --name "checkpoint"
            "{golemExe}" --mod-export "{entry.Title}"
            ```
            """;

        File.WriteAllText(Path.Combine(entry.WorkspaceRoot, "AGENTS.md"), md.TrimEnd() + "\n", Encoding.UTF8);
    }

    #endregion

    #region Live Diff Engine

    private sealed record DiffEqCacheEntry(long VanLen, long VanTicks, long ModLen, long ModTicks, bool Equal);

    private static readonly ConcurrentDictionary<string, Dictionary<string, DiffEqCacheEntry>> MemEqCaches = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, ModDiffSummary> LastDiffByProjectId = new(StringComparer.OrdinalIgnoreCase);

    public static ModDiffSummary? TryGetCachedLiveDiff(ModProjectEntry project)
        => !string.IsNullOrWhiteSpace(project.Id) && LastDiffByProjectId.TryGetValue(project.Id, out ModDiffSummary? cached)
            ? cached
            : null;

    private static string? GetDiffCacheFilePath(string? projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId)) return null;
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData)) return null;
        string safeId = new(projectId.Select(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-' ? ch : '_').ToArray());
        if (string.IsNullOrWhiteSpace(safeId)) return null;
        return Path.Combine(localAppData, "Golem", "mod_diff_cache", $"{safeId}.json");
    }

    public static ModDiffSummary ComputeLiveDiff(ModProjectEntry project)
    {
        var sw = Stopwatch.StartNew();
        var summary = new ModDiffSummary();

        if (project.Origin is ModOriginIds.Patcher or ModOriginIds.Collection
            && !Directory.Exists(project.VanillaPath)
            && !Directory.Exists(project.ModdedPath))
        {
            sw.Stop();
            summary.ScanDurationMs = sw.ElapsedMilliseconds;
            if (!string.IsNullOrWhiteSpace(project.Id)) LastDiffByProjectId[project.Id] = summary;
            return summary;
        }

        if (string.IsNullOrWhiteSpace(project.VanillaPath) || !Directory.Exists(project.VanillaPath))
        {
            summary.IsVanillaMissing = true;
        }
        if (string.IsNullOrWhiteSpace(project.ModdedPath) || !Directory.Exists(project.ModdedPath))
        {
            summary.IsModdedMissing = true;
        }
        if (summary.IsVanillaMissing || summary.IsModdedMissing)
        {
            sw.Stop();
            summary.ScanDurationMs = sw.ElapsedMilliseconds;
            if (!string.IsNullOrWhiteSpace(project.Id)) LastDiffByProjectId[project.Id] = summary;
            return summary;
        }

        var favSet = new HashSet<string>(
            project.FavoriteFiles.Select(NormalizeRelPath),
            StringComparer.OrdinalIgnoreCase);

        // Same directory (Git source fork or Dual-Layer port/mods/)
        if (string.Equals(
            WorkspaceRegistryService.NormalizePathKey(project.VanillaPath),
            WorkspaceRegistryService.NormalizePathKey(project.ModdedPath),
            StringComparison.OrdinalIgnoreCase))
        {
            ComputeSingleDirDiff(project, favSet, summary);
            sw.Stop();
            summary.ScanDurationMs = sw.ElapsedMilliseconds;
            if (!string.IsNullOrWhiteSpace(project.Id)) LastDiffByProjectId[project.Id] = summary;
            return summary;
        }

        Dictionary<string, FileInfo> vanillaFiles = EnumerateModTreeFiles(project.VanillaPath, project.PreservePaths);
        Dictionary<string, FileInfo> moddedFiles = EnumerateModTreeFiles(project.ModdedPath, project.PreservePaths);

        string? cachePath = GetDiffCacheFilePath(project.Id);
        Dictionary<string, DiffEqCacheEntry> eqCache = !string.IsNullOrWhiteSpace(cachePath)
            ? MemEqCaches.GetOrAdd(cachePath, path =>
            {
                if (File.Exists(path))
                {
                    try
                    {
                        var loaded = JsonSerializer.Deserialize<Dictionary<string, DiffEqCacheEntry>>(File.ReadAllText(path));
                        if (loaded is not null)
                        {
                            return new Dictionary<string, DiffEqCacheEntry>(loaded, StringComparer.OrdinalIgnoreCase);
                        }
                    }
                    catch { }
                }
                return new Dictionary<string, DiffEqCacheEntry>(StringComparer.OrdinalIgnoreCase);
            })
            : new Dictionary<string, DiffEqCacheEntry>(StringComparer.OrdinalIgnoreCase);
        bool cacheDirty = false;

        DateTime? latestEdit = null;
        var changes = new List<ModFileDiffEntry>();

        foreach ((string rel, FileInfo modInfo) in moddedFiles)
        {
            if (!vanillaFiles.TryGetValue(rel, out FileInfo? vanInfo))
            {
                changes.Add(new ModFileDiffEntry
                {
                    RelativePath = rel,
                    Kind = ModFileChangeKind.Added,
                    ModdedSizeBytes = modInfo.Length,
                    VanillaSizeBytes = 0,
                    LastWriteUtc = modInfo.LastWriteTimeUtc,
                    IsFavorite = favSet.Contains(rel)
                });
                summary.AddedCount++;
                summary.TotalChangedBytes += modInfo.Length;
                if (latestEdit is null || modInfo.LastWriteTimeUtc > latestEdit) latestEdit = modInfo.LastWriteTimeUtc;
                continue;
            }

            bool equal;
            if (vanInfo.Length == modInfo.Length && vanInfo.LastWriteTimeUtc != modInfo.LastWriteTimeUtc)
            {
                long vLen = vanInfo.Length;
                long vTicks = vanInfo.LastWriteTimeUtc.Ticks;
                long mLen = modInfo.Length;
                long mTicks = modInfo.LastWriteTimeUtc.Ticks;
                DiffEqCacheEntry? cached;
                lock (eqCache)
                {
                    eqCache.TryGetValue(rel, out cached);
                }
                if (cached is not null
                    && cached.VanLen == vLen
                    && cached.VanTicks == vTicks
                    && cached.ModLen == mLen
                    && cached.ModTicks == mTicks)
                {
                    equal = cached.Equal;
                }
                else
                {
                    equal = AreFilesEquivalentFast(vanInfo, modInfo);
                    lock (eqCache)
                    {
                        eqCache[rel] = new DiffEqCacheEntry(vLen, vTicks, mLen, mTicks, equal);
                    }
                    cacheDirty = true;
                }
            }
            else
            {
                equal = AreFilesEquivalentFast(vanInfo, modInfo);
            }

            if (!equal)
            {
                changes.Add(new ModFileDiffEntry
                {
                    RelativePath = rel,
                    Kind = ModFileChangeKind.Modified,
                    ModdedSizeBytes = modInfo.Length,
                    VanillaSizeBytes = vanInfo.Length,
                    LastWriteUtc = modInfo.LastWriteTimeUtc,
                    IsFavorite = favSet.Contains(rel)
                });
                summary.ModifiedCount++;
                summary.TotalChangedBytes += modInfo.Length;
                if (latestEdit is null || modInfo.LastWriteTimeUtc > latestEdit) latestEdit = modInfo.LastWriteTimeUtc;
            }
        }

        if (cacheDirty && !string.IsNullOrWhiteSpace(cachePath))
        {
            try
            {
                Dictionary<string, DiffEqCacheEntry> snapshot;
                lock (eqCache)
                {
                    snapshot = new Dictionary<string, DiffEqCacheEntry>(eqCache, StringComparer.OrdinalIgnoreCase);
                }
                WriteJsonAtomic(cachePath, snapshot);
            }
            catch { }
        }

        foreach ((string rel, FileInfo vanInfo) in vanillaFiles)
        {
            if (!moddedFiles.ContainsKey(rel))
            {
                changes.Add(new ModFileDiffEntry
                {
                    RelativePath = rel,
                    Kind = ModFileChangeKind.Deleted,
                    ModdedSizeBytes = 0,
                    VanillaSizeBytes = vanInfo.Length,
                    LastWriteUtc = null,
                    IsFavorite = favSet.Contains(rel)
                });
                summary.DeletedCount++;
            }
        }

        summary.Changes = changes
            .OrderByDescending(c => c.IsFavorite)
            .ThenBy(c => c.Kind)
            .ThenBy(c => c.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
        summary.TotalChangedCount = summary.Changes.Count;
        summary.LatestEditUtc = latestEdit;
        sw.Stop();
        summary.ScanDurationMs = sw.ElapsedMilliseconds;
        if (!string.IsNullOrWhiteSpace(project.Id))
        {
            LastDiffByProjectId[project.Id] = summary;
        }
        return summary;
    }

    private static bool AreFilesEquivalentFast(FileInfo vanInfo, FileInfo modInfo)
    {
        if (vanInfo.Length != modInfo.Length)
        {
            return false;
        }

        // Exact 100ns NTFS timestamp + length match means unchanged without opening/hashing GBs of files;
        // still hash tiny files modified within the last 5s (catches same-tick edits and fast unit tests).
        if (vanInfo.LastWriteTimeUtc == modInfo.LastWriteTimeUtc)
        {
            bool recentlyWrittenSmallFile = vanInfo.Length <= 64L * 1024L
                && Math.Abs((DateTime.UtcNow - modInfo.LastWriteTimeUtc).TotalSeconds) < 5.0;
            if (!recentlyWrittenSmallFile)
            {
                return true;
            }
        }

        if (OperatingSystem.IsWindows()
            && TryGetNtfsFileId(vanInfo.FullName, out ulong vanId, out uint vanVol)
            && TryGetNtfsFileId(modInfo.FullName, out ulong modId, out uint modVol)
            && vanVol == modVol
            && vanId == modId)
        {
            return true;
        }

        return FilesHaveSameContentsFast(vanInfo.FullName, modInfo.FullName);
    }

    private static void ComputeSingleDirDiff(
        ModProjectEntry project,
        HashSet<string> favSet,
        ModDiffSummary summary)
    {
        string gitMarker = Path.Combine(project.ModdedPath, ".git");
        if ((Directory.Exists(gitMarker) || File.Exists(gitMarker))
            && TryComputeSingleDirGitDiff(project, favSet, summary))
        {
            return;
        }

        List<SiloedModEntry> siloed = DiscoverSiloedMods(project.ModdedPath);
        if (siloed.Count > 0 && TryComputeSiloedFolderModsDiff(project, siloed, favSet, summary))
        {
            return;
        }

        string? manifestPath = FindDualLayerManifestPath(project);
        if (!string.IsNullOrWhiteSpace(manifestPath)
            && TryComputeDualLayerManifestDiff(project, manifestPath, favSet, summary))
        {
            return;
        }

        summary.DiffSource = "None";
    }

    public static void EnsurePortModsDirectory(string portDir)
    {
        if (string.IsNullOrWhiteSpace(portDir) || !Directory.Exists(portDir)) return;
        try
        {
            Directory.CreateDirectory(Path.Combine(portDir, "mods"));
        }
        catch { }
    }

    public static List<SiloedModEntry> DiscoverSiloedMods(string portDir)
    {
        var result = new List<SiloedModEntry>();
        if (string.IsNullOrWhiteSpace(portDir)) return result;

        string modsRoot = Path.Combine(portDir, "mods");
        if (!Directory.Exists(modsRoot)) return result;

        var disabledFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var legacyGameplayMods = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        string settingsPath = Path.Combine(portDir, "userdata", "settings.json");
        if (File.Exists(settingsPath))
        {
            try
            {
                JsonNode? root = JsonNode.Parse(File.ReadAllText(settingsPath));
                if (root?["mods"] is JsonObject modsObj
                    && modsObj["disabled_folders"] is JsonArray disArr)
                {
                    foreach (JsonNode? item in disArr)
                    {
                        if (item is JsonValue sv && sv.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s))
                        {
                            disabledFolders.Add(s.Trim());
                        }
                    }
                }
                if (root?["gameplay_mods"] is JsonObject gmObj)
                {
                    foreach (var kv in gmObj)
                    {
                        if (kv.Value is JsonValue bv && bv.TryGetValue(out bool b))
                        {
                            legacyGameplayMods[kv.Key] = b;
                        }
                    }
                }
            }
            catch { }
        }

        IEnumerable<string> dirs;
        try
        {
            dirs = Directory.GetDirectories(modsRoot)
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return result;
        }

        int order = 0;
        foreach (string dir in dirs)
        {
            string folderName = Path.GetFileName(dir);
            if (string.IsNullOrWhiteSpace(folderName)
                || folderName.StartsWith(".", StringComparison.Ordinal)
                || folderName.StartsWith("_", StringComparison.Ordinal))
            {
                continue;
            }

            order++;
            var entry = new SiloedModEntry
            {
                LoadOrder = order,
                FolderName = folderName,
                FolderPath = dir,
                Id = folderName,
                Name = folderName,
                Source = "custom",
                DefaultEnabled = true
            };

            string manifestPath = Path.Combine(dir, "mod.json");
            if (File.Exists(manifestPath))
            {
                entry.ManifestPath = manifestPath;
                try
                {
                    JsonNode? mj = JsonNode.Parse(File.ReadAllText(manifestPath));
                    string? jId = mj?["id"]?.GetValue<string>();
                    string? jName = mj?["name"]?.GetValue<string>();
                    string? jCat = mj?["category"]?.GetValue<string>();
                    string? jSrc = mj?["source"]?.GetValue<string>();
                    string? jVan = mj?["vanilla_behavior"]?.GetValue<string>();
                    string? jMod = mj?["modded_behavior"]?.GetValue<string>();
                    string? jApply = mj?["apply_mode"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(jId)) entry.Id = jId.Trim();
                    if (!string.IsNullOrWhiteSpace(jName)) entry.Name = jName.Trim();
                    if (!string.IsNullOrWhiteSpace(jCat)) entry.Category = jCat.Trim();
                    if (!string.IsNullOrWhiteSpace(jSrc)) entry.Source = jSrc.Trim();
                    if (!string.IsNullOrWhiteSpace(jVan)) entry.VanillaBehavior = jVan.Trim();
                    if (!string.IsNullOrWhiteSpace(jMod)) entry.ModdedBehavior = jMod.Trim();
                    if (!string.IsNullOrWhiteSpace(jApply)) entry.ApplyMode = jApply.Trim();
                    if (mj?["default_enabled"] is JsonValue dv && dv.TryGetValue(out bool defEn))
                    {
                        entry.DefaultEnabled = defEn;
                    }
                }
                catch { }
            }

            try
            {
                entry.Files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                    .Select(f => NormalizeRelPath(Path.GetRelativePath(portDir, f)))
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch { }

            if (disabledFolders.Contains(folderName))
            {
                entry.Enabled = false;
            }
            else if (legacyGameplayMods.TryGetValue(entry.Id, out bool legacyBool) && !legacyBool)
            {
                entry.Enabled = false;
            }
            else
            {
                entry.Enabled = entry.DefaultEnabled;
            }

            result.Add(entry);
        }

        return result;
    }

    public static void SetSiloedModEnabled(string portDir, string folderName, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(portDir) || string.IsNullOrWhiteSpace(folderName)) return;

        string settingsPath = Path.Combine(portDir, "userdata", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);

        JsonObject root = File.Exists(settingsPath)
            ? (JsonNode.Parse(File.ReadAllText(settingsPath)) as JsonObject ?? new JsonObject())
            : new JsonObject { ["version"] = 8 };

        JsonObject modsObj = root["mods"] as JsonObject ?? new JsonObject();
        modsObj["enabled"] = true;

        var disabledList = new List<string>();
        if (modsObj["disabled_folders"] is JsonArray prevArr)
        {
            foreach (JsonNode? node in prevArr)
            {
                if (node is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s))
                {
                    string trimmed = s.Trim();
                    if (!trimmed.Equals(folderName, StringComparison.OrdinalIgnoreCase)
                        && !disabledList.Any(x => x.Equals(trimmed, StringComparison.OrdinalIgnoreCase)))
                    {
                        disabledList.Add(trimmed);
                    }
                }
            }
        }
        if (!enabled)
        {
            disabledList.Add(folderName.Trim());
        }

        var nextArr = new JsonArray();
        foreach (string item in disabledList.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            nextArr.Add(JsonValue.Create(item));
        }
        modsObj["disabled_folders"] = nextArr;
        root["mods"] = modsObj;

        SiloedModEntry? matched = DiscoverSiloedMods(portDir)
            .FirstOrDefault(m => m.FolderName.Equals(folderName, StringComparison.OrdinalIgnoreCase));
        if (matched is not null && root["gameplay_mods"] is JsonObject gmObj && gmObj.ContainsKey(matched.Id))
        {
            gmObj[matched.Id] = enabled;
        }

        WriteJsonAtomic(settingsPath, root);
    }

    private static bool TryComputeSiloedFolderModsDiff(
        ModProjectEntry project,
        List<SiloedModEntry> siloed,
        HashSet<string> favSet,
        ModDiffSummary summary)
    {
        var byRel = new Dictionary<string, ModFileDiffEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (SiloedModEntry mod in siloed)
        {
            foreach (string rel in mod.Files)
            {
                AddSingleDirEntry(byRel, project, favSet, rel, ModFileChangeKind.Added);
            }
        }

        FinalizeSingleDirSummary(byRel, summary, "Mod Layer");
        return true;
    }

    private static string? FindDualLayerManifestPath(ModProjectEntry project)
    {
        if (!string.IsNullOrWhiteSpace(project.WorkshopPath))
        {
            string workshopDir = Path.IsPathRooted(project.WorkshopPath)
                ? project.WorkshopPath
                : Path.GetFullPath(Path.Combine(project.ModdedPath, project.WorkshopPath));
            string candidate = Path.Combine(workshopDir, "mods_manifest.json");
            if (File.Exists(candidate)) return candidate;
        }

        string fallback = Path.Combine(project.ModdedPath, "port", "mods", "mods_manifest.json");
        return File.Exists(fallback) ? fallback : null;
    }

    private static bool TryComputeSingleDirGitDiff(
        ModProjectEntry project,
        HashSet<string> favSet,
        ModDiffSummary summary)
    {
        string gitExe = FindGitExecutable();
        if (!TryRunGitStdout(gitExe, project.ModdedPath, "-c core.quotepath=false status --porcelain=v1 -uall -z", out string statusOut))
        {
            return false;
        }

        var byRel = new Dictionary<string, ModFileDiffEntry>(StringComparer.OrdinalIgnoreCase);
        string[] tokens = statusOut.Split('\0');
        for (int i = 0; i < tokens.Length; i++)
        {
            string entry = tokens[i];
            if (entry.Length < 4) continue;
            char x = entry[0];
            char y = entry[1];
            string rawPath = entry[3..];
            if (x is 'R' or 'C' || y is 'R' or 'C')
            {
                i++; // Consume original path emitted by -z for renames/copies
            }

            ModFileChangeKind kind = (x == '?' && y == '?') || x == 'A' || y == 'A'
                ? ModFileChangeKind.Added
                : (x == 'D' || y == 'D' ? ModFileChangeKind.Deleted : ModFileChangeKind.Modified);
            AddSingleDirEntry(byRel, project, favSet, rawPath, kind);
        }

        // Include committed fork changes ahead of upstream tracking branch when configured
        if (TryRunGitStdout(gitExe, project.ModdedPath, "-c core.quotepath=false diff --name-status -z @{u}..HEAD", out string aheadOut))
        {
            string[] aheadTokens = aheadOut.Split('\0');
            for (int i = 0; i + 1 < aheadTokens.Length; i += 2)
            {
                string st = aheadTokens[i];
                if (string.IsNullOrWhiteSpace(st)) continue;
                char code = st[0];
                string relRaw;
                if (code is 'R' or 'C' && i + 2 < aheadTokens.Length)
                {
                    relRaw = aheadTokens[i + 2];
                    i++;
                }
                else
                {
                    relRaw = aheadTokens[i + 1];
                }

                ModFileChangeKind kind = code == 'A'
                    ? ModFileChangeKind.Added
                    : (code == 'D' ? ModFileChangeKind.Deleted : ModFileChangeKind.Modified);
                if (!byRel.ContainsKey(NormalizeRelPath(relRaw)))
                {
                    AddSingleDirEntry(byRel, project, favSet, relRaw, kind);
                }
            }
        }

        FinalizeSingleDirSummary(byRel, summary, "Git");
        return true;
    }

    private static bool TryComputeDualLayerManifestDiff(
        ModProjectEntry project,
        string manifestPath,
        HashSet<string> favSet,
        ModDiffSummary summary)
    {
        string? modsDir = Path.GetDirectoryName(manifestPath);
        if (string.IsNullOrWhiteSpace(modsDir) || !Directory.Exists(modsDir))
        {
            return false;
        }

        var byRel = new Dictionary<string, ModFileDiffEntry>(StringComparer.OrdinalIgnoreCase);

        // 1. All files inside port/mods/ (normalized relative to project root)
        Dictionary<string, FileInfo> modLayerFiles = EnumerateModTreeFiles(modsDir, project.PreservePaths);
        foreach (FileInfo fi in modLayerFiles.Values)
        {
            string rel = NormalizeRelPath(Path.GetRelativePath(project.ModdedPath, fi.FullName));
            AddSingleDirEntry(byRel, project, favSet, rel, ModFileChangeKind.Added, fi);
        }

        // 2. Any extra files explicitly declared in mods_manifest.json (e.g. patches or hooks outside port/mods/)
        try
        {
            JsonNode? root = JsonNode.Parse(File.ReadAllText(manifestPath));
            var declaredPaths = new List<string>();
            static void CollectStrings(JsonNode? arrNode, List<string> target)
            {
                if (arrNode is not JsonArray arr) return;
                foreach (JsonNode? item in arr)
                {
                    if (item is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s))
                    {
                        target.Add(s);
                    }
                }
            }

            if (root?["mods"] is JsonArray modsArr)
            {
                foreach (JsonNode? modNode in modsArr)
                {
                    CollectStrings(modNode?["files"], declaredPaths);
                }
            }
            CollectStrings(root?["files"], declaredPaths);
            CollectStrings(root?["hook_files"], declaredPaths);

            foreach (string rawRel in declaredPaths)
            {
                string norm = NormalizeRelPath(rawRel);
                if (byRel.ContainsKey(norm)) continue;
                try
                {
                    string full = ResolveSafeUnderRoot(project.ModdedPath, norm);
                    if (File.Exists(full))
                    {
                        AddSingleDirEntry(byRel, project, favSet, norm, ModFileChangeKind.Modified, new FileInfo(full));
                    }
                }
                catch { }
            }
        }
        catch { }

        FinalizeSingleDirSummary(byRel, summary, "Mod Layer");
        return true;
    }

    private static void AddSingleDirEntry(
        Dictionary<string, ModFileDiffEntry> byRel,
        ModProjectEntry project,
        HashSet<string> favSet,
        string rawRel,
        ModFileChangeKind kind,
        FileInfo? existingInfo = null)
    {
        string rel = NormalizeRelPath(rawRel);
        if (string.IsNullOrWhiteSpace(rel) || rel.StartsWith("../", StringComparison.Ordinal)) return;

        string fileName = Path.GetFileName(rel);
        if (fileName.StartsWith(".golem_", StringComparison.OrdinalIgnoreCase)) return;
        if (IsPreservedPath(rel, project.PreservePaths)) return;

        FileInfo? fi = existingInfo;
        if (fi is null && kind != ModFileChangeKind.Deleted)
        {
            try
            {
                string full = ResolveSafeUnderRoot(project.ModdedPath, rel);
                if (Directory.Exists(full)) return;
                if (File.Exists(full)) fi = new FileInfo(full);
            }
            catch { return; }
        }

        byRel[rel] = new ModFileDiffEntry
        {
            RelativePath = rel,
            Kind = kind,
            ModdedSizeBytes = fi?.Length ?? 0,
            VanillaSizeBytes = 0,
            LastWriteUtc = fi?.LastWriteTimeUtc,
            IsFavorite = favSet.Contains(rel)
        };
    }

    private static void FinalizeSingleDirSummary(
        Dictionary<string, ModFileDiffEntry> byRel,
        ModDiffSummary summary,
        string diffSource)
    {
        DateTime? latestEdit = null;
        foreach (ModFileDiffEntry item in byRel.Values)
        {
            switch (item.Kind)
            {
                case ModFileChangeKind.Added:
                    summary.AddedCount++;
                    summary.TotalChangedBytes += item.ModdedSizeBytes;
                    break;
                case ModFileChangeKind.Deleted:
                    summary.DeletedCount++;
                    break;
                default:
                    summary.ModifiedCount++;
                    summary.TotalChangedBytes += item.ModdedSizeBytes;
                    break;
            }
            if (item.LastWriteUtc is DateTime dt && (latestEdit is null || dt > latestEdit))
            {
                latestEdit = dt;
            }
        }

        summary.Changes = byRel.Values
            .OrderByDescending(c => c.IsFavorite)
            .ThenBy(c => c.Kind)
            .ThenBy(c => c.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
        summary.TotalChangedCount = summary.Changes.Count;
        summary.LatestEditUtc = latestEdit;
        summary.DiffSource = diffSource;
    }

    private static string FindGitExecutable()
    {
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "toolchain", "shared", "git", "cmd", "git.exe"),
            @"R:\Golem and Kiln\Kiln\toolchain\shared\git\cmd\git.exe",
            @"R:\Golem\toolchain\shared\git\cmd\git.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd", "git.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Git", "cmd", "git.exe")
        ];
        foreach (string c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c) && File.Exists(c)) return c;
        }
        return "git";
    }

    private static bool TryRunGitStdout(string gitExe, string workingDir, string gitArgs, out string stdout)
    {
        stdout = "";
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = gitExe,
                    Arguments = $"-C \"{workingDir}\" {gitArgs}",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            if (!proc.Start()) return false;
            Task<string> readOut = proc.StandardOutput.ReadToEndAsync();
            Task<string> readErr = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(5000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            stdout = readOut.GetAwaiter().GetResult();
            _ = readErr.GetAwaiter().GetResult();
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static Dictionary<string, FileInfo> EnumerateModTreeFiles(string rootDir, IReadOnlyList<string> preservePatterns)
    {
        var result = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(rootDir)) return result;

        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0)
        {
            string cur = stack.Pop();
            try
            {
                foreach (string sub in Directory.GetDirectories(cur))
                {
                    try
                    {
                        if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                        {
                            continue;
                        }
                    }
                    catch { }
                    string name = Path.GetFileName(sub);
                    if (name.Equals(".git", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("_golem_vanilla_backup", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("workshop", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    string relDir = NormalizeRelPath(Path.GetRelativePath(rootDir, sub));
                    if (IsPreservedPath(relDir + "/", preservePatterns))
                    {
                        continue;
                    }
                    stack.Push(sub);
                }

                foreach (string file in Directory.GetFiles(cur))
                {
                    string name = Path.GetFileName(file);
                    if (name.StartsWith(".golem_", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    string rel = NormalizeRelPath(Path.GetRelativePath(rootDir, file));
                    if (IsPreservedPath(rel, preservePatterns))
                    {
                        continue;
                    }
                    result[rel] = new FileInfo(file);
                }
            }
            catch { }
        }

        return result;
    }

    public static bool IsPreservedPath(string relativePath, IReadOnlyList<string> preservePatterns)
    {
        string rel = NormalizeRelPath(relativePath);
        string fileName = Path.GetFileName(rel.TrimEnd('/'));
        foreach (string raw in preservePatterns)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string pat = NormalizeRelPath(raw);
            if (pat.EndsWith("/", StringComparison.Ordinal))
            {
                string dirPrefix = pat;
                string bareDir = pat.TrimEnd('/');
                if (rel.Equals(bareDir, StringComparison.OrdinalIgnoreCase)
                    || rel.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (pat.StartsWith("*.", StringComparison.Ordinal))
            {
                string ext = pat[1..];
                if (fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (rel.Equals(pat, StringComparison.OrdinalIgnoreCase)
                || fileName.Equals(pat, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    #endregion

    #region Content-Addressed Snapshots, Rollback, Consolidation & Staleness

    public static string GetSnapshotsRoot(ModProjectEntry project)
        => Path.Combine(project.WorkshopPath, SnapshotsDirName);

    public static string GetObjectsRoot(ModProjectEntry project)
        => Path.Combine(GetSnapshotsRoot(project), ObjectsDirName);

    public static ModSnapshotManifest CreateSnapshot(
        WorkspaceRegistryService registry,
        ModProjectEntry project,
        string name,
        string? note = null)
    {
        ModDiffSummary diff = ComputeLiveDiff(project);
        if (diff.IsModdedMissing)
        {
            throw new DirectoryNotFoundException($"Modded folder not found: {project.ModdedPath}");
        }

        string snapshotsDir = GetSnapshotsRoot(project);
        string objectsDir = GetObjectsRoot(project);
        Directory.CreateDirectory(snapshotsDir);
        Directory.CreateDirectory(objectsDir);

        string cleanName = string.IsNullOrWhiteSpace(name) ? "Snapshot" : name.Trim();
        string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        string slug = SanitizeSlug(cleanName);
        string id = $"{stamp}_{slug}";
        while (File.Exists(Path.Combine(snapshotsDir, $"{id}.json")))
        {
            id = $"{stamp}_{slug}_{Guid.NewGuid().ToString("N")[..4]}";
        }

        var records = new List<ModSnapshotFileRecord>(diff.Changes.Count);
        long totalBytes = 0;

        foreach (ModFileDiffEntry change in diff.Changes)
        {
            if (change.Kind == ModFileChangeKind.Deleted)
            {
                records.Add(new ModSnapshotFileRecord
                {
                    RelativePath = change.RelativePath,
                    Kind = ModFileChangeKind.Deleted,
                    Sha256 = "",
                    SizeBytes = 0,
                    CompressedBytes = 0
                });
                continue;
            }

            string srcFile = ResolveSafeUnderRoot(project.ModdedPath, change.RelativePath);
            if (!File.Exists(srcFile)) continue;

            string sha = ComputeSha256Hex(srcFile);
            long rawLen = new FileInfo(srcFile).Length;
            totalBytes += rawLen;

            string blobPath = GetObjectBlobPath(objectsDir, sha);
            if (!File.Exists(blobPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(blobPath)!);
                string tmpBlob = blobPath + $".{Guid.NewGuid():N}.tmp";
                using (FileStream input = new(srcFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (FileStream output = new(tmpBlob, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var gzip = new GZipStream(output, CompressionLevel.Optimal))
                {
                    input.CopyTo(gzip);
                }
                File.Move(tmpBlob, blobPath, overwrite: true);
            }

            records.Add(new ModSnapshotFileRecord
            {
                RelativePath = change.RelativePath,
                Kind = change.Kind,
                Sha256 = sha,
                SizeBytes = rawLen,
                CompressedBytes = new FileInfo(blobPath).Length
            });
        }

        string nowUtc = DateTime.UtcNow.ToString("O");
        var manifest = new ModSnapshotManifest
        {
            Id = id,
            Name = cleanName,
            Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            CreatedAtUtc = nowUtc,
            FileCount = records.Count,
            TotalBytes = totalBytes,
            Files = records
        };

        string manifestPath = Path.Combine(snapshotsDir, $"{id}.json");
        WriteJsonAtomic(manifestPath, manifest);

        project.LastSnapshotId = id;
        project.LastSnapshotUtc = nowUtc;
        project.StalenessDismissedUtc = null;
        project.StalenessDismissedFingerprint = null;
        SaveModProject(registry, project);

        return manifest;
    }

    public static ModSnapshotStoreStats GetSnapshotStoreStats(ModProjectEntry project)
    {
        var stats = new ModSnapshotStoreStats();
        if (string.IsNullOrWhiteSpace(project.WorkshopPath)) return stats;

        string snapshotsDir = GetSnapshotsRoot(project);
        if (!Directory.Exists(snapshotsDir)) return stats;

        foreach (string file in Directory.EnumerateFiles(snapshotsDir, "*.json", SearchOption.TopDirectoryOnly))
        {
            try
            {
                ModSnapshotManifest? m = JsonSerializer.Deserialize<ModSnapshotManifest>(File.ReadAllText(file));
                if (m is not null && !string.IsNullOrWhiteSpace(m.Id))
                {
                    stats.Snapshots.Add(m);
                }
            }
            catch { }
        }

        stats.Snapshots = stats.Snapshots
            .OrderByDescending(s => s.CreatedAtUtc, StringComparer.Ordinal)
            .ToList();
        stats.SnapshotCount = stats.Snapshots.Count;

        string objectsDir = GetObjectsRoot(project);
        if (Directory.Exists(objectsDir))
        {
            foreach (string blob in Directory.EnumerateFiles(objectsDir, "*.gz", SearchOption.AllDirectories))
            {
                stats.BlobCount++;
                try { stats.ObjectsBytes += new FileInfo(blob).Length; } catch { }
            }
        }

        return stats;
    }

    public static void RestoreSnapshot(ModProjectEntry project, string snapshotId)
    {
        if (!Directory.Exists(project.VanillaPath))
        {
            throw new DirectoryNotFoundException($"Vanilla folder missing: {project.VanillaPath}");
        }
        if (!Directory.Exists(project.ModdedPath))
        {
            throw new DirectoryNotFoundException($"Modded folder missing: {project.ModdedPath}");
        }

        string snapshotsDir = GetSnapshotsRoot(project);
        string objectsDir = GetObjectsRoot(project);
        string manifestPath = Path.Combine(snapshotsDir, $"{snapshotId}.json");
        if (!File.Exists(manifestPath))
        {
            throw new FileNotFoundException($"Snapshot manifest not found: {snapshotId}");
        }

        ModSnapshotManifest target = JsonSerializer.Deserialize<ModSnapshotManifest>(File.ReadAllText(manifestPath))
            ?? throw new InvalidDataException($"Corrupt snapshot manifest: {snapshotId}");

        // Validate all required blobs exist before mutating Modded/
        foreach (ModSnapshotFileRecord rec in target.Files)
        {
            if (rec.Kind == ModFileChangeKind.Deleted || string.IsNullOrWhiteSpace(rec.Sha256)) continue;
            string blobPath = GetObjectBlobPath(objectsDir, rec.Sha256);
            if (!File.Exists(blobPath))
            {
                throw new FileNotFoundException($"Missing snapshot blob {rec.Sha256} for {rec.RelativePath}");
            }
        }

        var targetByRel = target.Files.ToDictionary(f => NormalizeRelPath(f.RelativePath), StringComparer.OrdinalIgnoreCase);

        // 1. Revert any current non-preserved diffs that aren't in the target snapshot
        //    (skip when VanillaPath == ModdedPath so single-dir Git/Mod-Layer workspaces never delete untracked files)
        bool sameDir = string.Equals(
            WorkspaceRegistryService.NormalizePathKey(project.VanillaPath),
            WorkspaceRegistryService.NormalizePathKey(project.ModdedPath),
            StringComparison.OrdinalIgnoreCase);
        if (!sameDir)
        {
            ModDiffSummary liveDiff = ComputeLiveDiff(project);
            foreach (ModFileDiffEntry live in liveDiff.Changes)
            {
                string rel = NormalizeRelPath(live.RelativePath);
                if (targetByRel.ContainsKey(rel)) continue;

                string moddedFile = ResolveSafeUnderRoot(project.ModdedPath, rel);
                string vanillaFile = ResolveSafeUnderRoot(project.VanillaPath, rel);

                if (live.Kind == ModFileChangeKind.Added)
                {
                    UnlinkOrDeleteFile(moddedFile, null, keepVanillaReadOnly: false);
                }
                else if (File.Exists(vanillaFile))
                {
                    RestoreFileFromVanilla(vanillaFile, moddedFile, project.UseHardlinks);
                }
            }
        }

        // 2. Apply exact state from target snapshot (always unlink/delete destination first!)
        foreach (ModSnapshotFileRecord rec in target.Files)
        {
            string rel = NormalizeRelPath(rec.RelativePath);
            if (IsPreservedPath(rel, project.PreservePaths)) continue;

            string moddedFile = ResolveSafeUnderRoot(project.ModdedPath, rel);
            string vanillaFile = ResolveSafeUnderRoot(project.VanillaPath, rel);

            if (rec.Kind == ModFileChangeKind.Deleted)
            {
                UnlinkOrDeleteFile(moddedFile, File.Exists(vanillaFile) ? vanillaFile : null, project.UseHardlinks);
                continue;
            }

            string blobPath = GetObjectBlobPath(objectsDir, rec.Sha256);
            Directory.CreateDirectory(Path.GetDirectoryName(moddedFile)!);
            UnlinkOrDeleteFile(moddedFile, File.Exists(vanillaFile) ? vanillaFile : null, project.UseHardlinks);

            string tmpFile = moddedFile + $".{Guid.NewGuid():N}.tmp";
            using (FileStream input = new(blobPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var gzip = new GZipStream(input, CompressionMode.Decompress))
            using (FileStream output = new(tmpFile, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                gzip.CopyTo(output);
            }
            File.Move(tmpFile, moddedFile, overwrite: true);
        }
    }

    public static (int DeletedBlobs, long ReclaimedBytes) DeleteSnapshot(ModProjectEntry project, string snapshotId)
    {
        string snapshotsDir = GetSnapshotsRoot(project);
        string manifestPath = Path.Combine(snapshotsDir, $"{snapshotId}.json");
        if (File.Exists(manifestPath))
        {
            File.Delete(manifestPath);
        }
        return GarbageCollectBlobs(project);
    }

    public static ModSnapshotConsolidateResult ConsolidateSnapshots(
        WorkspaceRegistryService registry,
        ModProjectEntry project,
        string? name = null,
        string? note = null)
    {
        string cleanName = string.IsNullOrWhiteSpace(name) ? "Milestone Baseline" : name.Trim();
        ModSnapshotManifest fresh = CreateSnapshot(registry, project, cleanName, note);

        string snapshotsDir = GetSnapshotsRoot(project);
        int deletedSnapshots = 0;
        if (Directory.Exists(snapshotsDir))
        {
            foreach (string file in Directory.EnumerateFiles(snapshotsDir, "*.json", SearchOption.TopDirectoryOnly))
            {
                string fileId = Path.GetFileNameWithoutExtension(file);
                if (string.Equals(fileId, fresh.Id, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    File.Delete(file);
                    deletedSnapshots++;
                }
                catch { }
            }
        }

        (int deletedBlobs, long reclaimed) = GarbageCollectBlobs(project);
        return new ModSnapshotConsolidateResult
        {
            Success = true,
            DeletedSnapshots = deletedSnapshots,
            DeletedBlobs = deletedBlobs,
            ReclaimedBytes = reclaimed,
            NewSnapshot = fresh,
            Message = $"Consolidated into '{fresh.Name}' (removed {deletedSnapshots} old snapshot(s), {deletedBlobs} blob(s), reclaimed {ToolchainManagerService.FormatBytes(reclaimed)})."
        };
    }

    public static (int DeletedBlobs, long ReclaimedBytes) GarbageCollectBlobs(ModProjectEntry project)
    {
        ModSnapshotStoreStats stats = GetSnapshotStoreStats(project);
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ModSnapshotManifest m in stats.Snapshots)
        {
            foreach (ModSnapshotFileRecord f in m.Files)
            {
                if (!string.IsNullOrWhiteSpace(f.Sha256))
                {
                    referenced.Add(f.Sha256);
                }
            }
        }

        string objectsDir = GetObjectsRoot(project);
        if (!Directory.Exists(objectsDir)) return (0, 0);

        int deleted = 0;
        long reclaimed = 0;
        foreach (string blob in Directory.EnumerateFiles(objectsDir, "*.gz", SearchOption.AllDirectories))
        {
            string sha = Path.GetFileNameWithoutExtension(blob);
            if (!referenced.Contains(sha))
            {
                try
                {
                    long len = new FileInfo(blob).Length;
                    File.Delete(blob);
                    deleted++;
                    reclaimed += len;
                }
                catch { }
            }
        }

        return (deleted, reclaimed);
    }

    public static string BuildStalenessFingerprint(ModDiffSummary diff)
        => $"{diff.AddedCount}|{diff.ModifiedCount}|{diff.DeletedCount}|{diff.TotalChangedBytes}|{diff.LatestEditUtc?.Ticks ?? 0}";

    public static ModStalenessInfo CheckStaleness(
        ModProjectEntry project,
        ModDiffSummary diff,
        int thresholdDays)
    {
        if (thresholdDays <= 0) thresholdDays = 3;
        if (diff.IsVanillaMissing || diff.IsModdedMissing || diff.TotalChangedCount == 0)
        {
            return new ModStalenessInfo();
        }

        if (!string.IsNullOrWhiteSpace(project.StalenessDismissedFingerprint))
        {
            if (string.Equals(project.StalenessDismissedFingerprint, BuildStalenessFingerprint(diff), StringComparison.Ordinal))
            {
                return new ModStalenessInfo();
            }
        }
        else if (DateTime.TryParse(project.StalenessDismissedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime dismissedUtc)
            && (diff.LatestEditUtc is null || diff.LatestEditUtc <= dismissedUtc))
        {
            return new ModStalenessInfo();
        }

        DateTime referenceTime = DateTime.UtcNow;
        bool hasRef = false;
        if (DateTime.TryParse(project.LastSnapshotUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime snapUtc))
        {
            referenceTime = snapUtc;
            hasRef = true;
        }
        else if (DateTime.TryParse(project.AddedAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime addedUtc))
        {
            referenceTime = addedUtc;
            hasRef = true;
        }

        if (!hasRef)
        {
            return new ModStalenessInfo();
        }

        double days = (DateTime.UtcNow - referenceTime).TotalDays;
        if (days < thresholdDays)
        {
            return new ModStalenessInfo();
        }

        int wholeDays = Math.Max(thresholdDays, (int)Math.Floor(days));
        string msg = string.IsNullOrWhiteSpace(project.LastSnapshotUtc)
            ? $"{diff.TotalChangedCount} modified file(s) with no snapshot yet ({wholeDays}+ days idle)."
            : $"{diff.TotalChangedCount} modified file(s) since your last snapshot ({wholeDays} day(s) ago).";
        return new ModStalenessInfo
        {
            IsStale = true,
            DaysSinceLastSnapshot = wholeDays,
            ChangedCount = diff.TotalChangedCount,
            Message = msg
        };
    }

    #endregion

    #region Clean Export, Launch, Text Editor & Tunables

    public static (int FileCount, long ZipSizeBytes, string OutputZipPath) ExportCleanModZip(
        ModProjectEntry project,
        string outputZipPath)
    {
        ModDiffSummary diff = ComputeLiveDiff(project);
        if (diff.IsModdedMissing)
        {
            throw new DirectoryNotFoundException($"Modded folder not found: {project.ModdedPath}");
        }

        string fullOut = Path.GetFullPath(outputZipPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullOut)!);
        string tmpZip = fullOut + $".{Guid.NewGuid():N}.tmp";

        int count = 0;
        using (ZipArchive zip = ZipFile.Open(tmpZip, ZipArchiveMode.Create))
        {
            foreach (ModFileDiffEntry change in diff.Changes)
            {
                if (change.Kind == ModFileChangeKind.Deleted) continue;
                if (IsPreservedPath(change.RelativePath, project.PreservePaths)) continue;
                if (SkippedExportExtensions.Contains(Path.GetExtension(change.RelativePath))) continue;

                string src = ResolveSafeUnderRoot(project.ModdedPath, change.RelativePath);
                if (!File.Exists(src)) continue;

                zip.CreateEntryFromFile(src, NormalizeRelPath(change.RelativePath), CompressionLevel.Optimal);
                count++;
            }

            string readme = Path.Combine(project.WorkshopPath, "docs", "README.md");
            if (File.Exists(readme))
            {
                zip.CreateEntryFromFile(readme, "README.md", CompressionLevel.Optimal);
            }
            string license = Path.Combine(project.WorkspaceRoot, "LICENSE");
            if (File.Exists(license))
            {
                zip.CreateEntryFromFile(license, "LICENSE", CompressionLevel.Optimal);
            }
        }

        File.Move(tmpZip, fullOut, overwrite: true);
        return (count, new FileInfo(fullOut).Length, fullOut);
    }

    private const string AutoPatchStampFileName = ".golem_auto_patch.json";

    private sealed class AutoPatchStamp
    {
        public string PatcherPath { get; set; } = "";
        public string Fingerprint { get; set; } = "";
        public string AppliedUtc { get; set; } = "";
    }

    private static string? FindWorkshopCliPatcherExe(string? workshopPath)
    {
        if (string.IsNullOrWhiteSpace(workshopPath) || !Directory.Exists(workshopPath))
        {
            return null;
        }

        string[] searchDirs =
        [
            Path.Combine(workshopPath, "Patcher", "dist"),
            Path.Combine(workshopPath, "dist"),
            workshopPath
        ];

        foreach (string dir in searchDirs)
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                string? hit = Directory.EnumerateFiles(dir, "*Patcher.exe", SearchOption.TopDirectoryOnly)
                    .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(hit) && File.Exists(hit))
                {
                    return hit;
                }
            }
            catch { }
        }
        return null;
    }

    private static string? FindWorkshopSourceArg(ModProjectEntry project)
    {
        if (!string.IsNullOrWhiteSpace(project.WorkshopPath))
        {
            string sourcesDir = Path.Combine(project.WorkshopPath, "sources");
            if (Directory.Exists(sourcesDir))
            {
                try
                {
                    string? iso = Directory.EnumerateFiles(sourcesDir, "*.iso", SearchOption.TopDirectoryOnly)
                        .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                        .FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(iso)) return $"--iso \"{iso}\"";

                    string? archive = Directory.EnumerateFiles(sourcesDir, "*.*", SearchOption.TopDirectoryOnly)
                        .Where(f => f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                                 || f.EndsWith(".7z", StringComparison.OrdinalIgnoreCase)
                                 || f.EndsWith(".rar", StringComparison.OrdinalIgnoreCase))
                        .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                        .FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(archive)) return $"--iso \"{archive}\"";
                }
                catch { }
            }
        }

        if (!string.IsNullOrWhiteSpace(project.VanillaPath)
            && Directory.Exists(project.VanillaPath)
            && Directory.EnumerateFileSystemEntries(project.VanillaPath).Any())
        {
            return $"--existing \"{project.VanillaPath}\"";
        }

        return null;
    }

    private static string ComputePatcherFingerprint(string patcherExe)
    {
        var sb = new StringBuilder();
        string baseDir = Path.GetDirectoryName(patcherExe) ?? "";
        void AddFile(string path)
        {
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists) return;
                string rel = !string.IsNullOrWhiteSpace(baseDir)
                    ? Path.GetRelativePath(baseDir, path).Replace('\\', '/')
                    : fi.Name;
                sb.Append(rel).Append(':').Append(fi.Length).Append(':').Append(fi.LastWriteTimeUtc.Ticks).Append('\n');
            }
            catch { }
        }

        AddFile(patcherExe);
        foreach (string subName in new[] { "payload", "dgvoodoo" })
        {
            string sub = Path.Combine(baseDir, subName);
            if (!Directory.Exists(sub)) continue;
            try
            {
                foreach (string f in Directory.EnumerateFiles(sub, "*", SearchOption.AllDirectories)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    AddFile(f);
                }
            }
            catch { }
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// Automatically and silently runs a workshop CLI delta patcher (e.g. <c>Patcher\dist\*Patcher.exe --cli</c>)
    /// into <paramref name="project"/>'s <c>ModdedPath</c> whenever the modded build is missing or older than the patcher payload.
    /// </summary>
    public static bool TryAutoApplyWorkshopPatcher(ModProjectEntry project, Action<string>? log = null)
    {
        if (project is null
            || !string.Equals(project.Platform, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(project.ModdedPath))
        {
            return false;
        }

        string? patcherExe = FindWorkshopCliPatcherExe(project.WorkshopPath);
        if (string.IsNullOrWhiteSpace(patcherExe))
        {
            return false;
        }

        string moddedDir = Path.GetFullPath(project.ModdedPath);
        string stampPath = Path.Combine(moddedDir, AutoPatchStampFileName);
        string fingerprint = ComputePatcherFingerprint(patcherExe);

        bool targetExeExists = false;
        if (!string.IsNullOrWhiteSpace(project.ExeRelativePath)
            && !PcGameDeployService.IsUtilityExeName(Path.GetFileName(project.ExeRelativePath))
            && Directory.Exists(moddedDir))
        {
            try
            {
                targetExeExists = File.Exists(ResolveSafeUnderRoot(moddedDir, project.ExeRelativePath));
            }
            catch { }
        }

        if (targetExeExists && File.Exists(stampPath))
        {
            try
            {
                AutoPatchStamp? existing = JsonSerializer.Deserialize<AutoPatchStamp>(File.ReadAllText(stampPath));
                if (existing is not null && string.Equals(existing.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            catch { }
        }

        string? sourceArg = FindWorkshopSourceArg(project);
        if (string.IsNullOrWhiteSpace(sourceArg))
        {
            log?.Invoke($"[auto-patch] No source ISO/archive or Vanilla folder found for '{project.Title}'.");
            return false;
        }

        Directory.CreateDirectory(moddedDir);
        string args = $"--cli {sourceArg} --build \"{moddedDir}\"";
        log?.Invoke($"[auto-patch] Applying {Path.GetFileName(patcherExe)} silently -> {moddedDir}");

        var psi = new ProcessStartInfo
        {
            FileName = patcherExe,
            Arguments = args,
            WorkingDirectory = Path.GetDirectoryName(patcherExe) ?? moddedDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using Process? proc = Process.Start(psi);
        if (proc is null)
        {
            log?.Invoke($"[auto-patch] Failed to start {patcherExe}.");
            return false;
        }

        Task<string> outTask = proc.StandardOutput.ReadToEndAsync();
        Task<string> errTask = proc.StandardError.ReadToEndAsync();
        bool exited = proc.WaitForExit(180_000);
        if (!exited)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            log?.Invoke($"[auto-patch] Timed out running {Path.GetFileName(patcherExe)}.");
            return false;
        }

        string stderr = errTask.GetAwaiter().GetResult().Trim();
        string stdout = outTask.GetAwaiter().GetResult().Trim();
        if (proc.ExitCode != 0)
        {
            log?.Invoke($"[auto-patch] Patcher failed (exit {proc.ExitCode}): {(string.IsNullOrWhiteSpace(stderr) ? stdout : stderr)}");
            return false;
        }

        var stamp = new AutoPatchStamp
        {
            PatcherPath = patcherExe,
            Fingerprint = fingerprint,
            AppliedUtc = DateTime.UtcNow.ToString("O")
        };
        try
        {
            File.WriteAllText(stampPath, JsonSerializer.Serialize(stamp, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }

        log?.Invoke($"[auto-patch] Successfully updated '{project.Title}' in {moddedDir}.");
        return true;
    }

    public static Process? LaunchGame(ModProjectEntry project, bool modded)
    {
        if (modded && string.Equals(project.Platform, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                TryAutoApplyWorkshopPatcher(project);
            }
            catch { }
        }

        string baseDir = modded ? project.ModdedPath : project.VanillaPath;
        if (string.IsNullOrWhiteSpace(baseDir) || !Directory.Exists(baseDir))
        {
            throw new DirectoryNotFoundException($"{(modded ? "Modded" : "Vanilla")} folder not found: {baseDir}");
        }

        string? exeRel = project.ExeRelativePath;
        bool needFallback = string.IsNullOrWhiteSpace(exeRel)
            || !File.Exists(ResolveSafeUnderRoot(baseDir, exeRel))
            || PcGameDeployService.IsUtilityExeName(Path.GetFileName(exeRel));
        if (needFallback)
        {
            string? recommended = TryFindRecommendedExeRelative(baseDir, project.Title);
            if (!string.IsNullOrWhiteSpace(recommended))
            {
                exeRel = recommended;
            }
        }
        if (string.IsNullOrWhiteSpace(exeRel))
        {
            throw new FileNotFoundException($"No executable found inside {baseDir}");
        }

        string exeFull = ResolveSafeUnderRoot(baseDir, exeRel);
        if (!File.Exists(exeFull))
        {
            throw new FileNotFoundException($"Executable not found: {exeFull}");
        }

        string launchArgs = "";
        string workDir = Path.GetDirectoryName(exeFull) ?? baseDir;
        if (project.Origin == ModOriginIds.ConsolePort)
        {
            string? logPath = PortLogService.ResolveLogPath(baseDir);
            string label = project.Title;
            PortLogService.LaunchWithLogging(exeFull, launchArgs, workDir, label, logPath);
            return null;
        }

        var psi = new ProcessStartInfo
        {
            FileName = exeFull,
            Arguments = launchArgs,
            WorkingDirectory = workDir,
            UseShellExecute = true
        };
        return Process.Start(psi);
    }

    public static bool IsEditableTextFile(string fullPath)
    {
        if (!File.Exists(fullPath)) return false;
        string ext = Path.GetExtension(fullPath);
        if (!EditableTextExtensions.Contains(ext)) return false;
        try
        {
            var info = new FileInfo(fullPath);
            if (info.Length > 2 * 1024 * 1024) return false;
            byte[] buf = new byte[Math.Min(4096, (int)info.Length)];
            using FileStream fs = new(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int read = fs.Read(buf, 0, buf.Length);
            for (int i = 0; i < read; i++)
            {
                if (buf[i] == 0) return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void WriteEditableTextFileSafe(ModProjectEntry project, string targetFullPath, string contents)
    {
        string full = Path.GetFullPath(targetFullPath);
        string? vanillaCounterpart = null;
        if (!string.IsNullOrWhiteSpace(project.ModdedPath) && !string.IsNullOrWhiteSpace(project.VanillaPath))
        {
            string modNorm = WorkspaceRegistryService.NormalizePathKey(project.ModdedPath) + Path.DirectorySeparatorChar;
            if (full.StartsWith(modNorm, StringComparison.OrdinalIgnoreCase))
            {
                string rel = Path.GetRelativePath(project.ModdedPath, full);
                string cand = Path.Combine(project.VanillaPath, rel);
                if (File.Exists(cand)) vanillaCounterpart = cand;
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        UnlinkOrDeleteFile(full, vanillaCounterpart, project.UseHardlinks);
        File.WriteAllText(full, contents, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    public static string GetTunablesFilePath(ModProjectEntry project)
        => Path.Combine(project.WorkshopPath, TunablesFileName);

    public static ModTunablesDocument LoadTunables(ModProjectEntry project)
    {
        string path = GetTunablesFilePath(project);
        if (!File.Exists(path))
        {
            return new ModTunablesDocument();
        }

        ModTunablesDocument doc;
        try
        {
            doc = JsonSerializer.Deserialize<ModTunablesDocument>(File.ReadAllText(path)) ?? new ModTunablesDocument();
        }
        catch
        {
            return new ModTunablesDocument();
        }

        foreach (ModTunableDef t in doc.Tunables)
        {
            string? resolvedFile = ResolveTunableFilePath(project, t.File);
            if (!string.IsNullOrWhiteSpace(resolvedFile) && File.Exists(resolvedFile))
            {
                string? liveVal = TryReadTunableValueFromFile(resolvedFile, t);
                if (liveVal is not null)
                {
                    t.CurrentValue = liveVal;
                }
            }
            t.CurrentValue ??= t.DefaultValue;
        }

        return doc;
    }

    public static void SaveTunables(ModProjectEntry project, ModTunablesDocument doc)
    {
        string path = GetTunablesFilePath(project);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        WriteJsonAtomic(path, doc);
    }

    public static void ApplyTunableValue(ModProjectEntry project, ModTunableDef tunable, string newValue)
    {
        string? targetPath = ResolveTunableFilePath(project, tunable.File);
        if (string.IsNullOrWhiteSpace(targetPath) || !File.Exists(targetPath))
        {
            throw new FileNotFoundException($"Tunable target file not found: {tunable.File}");
        }

        string text = File.ReadAllText(targetPath);
        string updatedText = UpdateTunableText(text, tunable, newValue);
        WriteEditableTextFileSafe(project, targetPath, updatedText);

        tunable.CurrentValue = newValue;
        ModTunablesDocument doc = LoadTunables(project);
        ModTunableDef? stored = doc.Tunables.FirstOrDefault(x =>
            string.Equals(x.Id, tunable.Id, StringComparison.OrdinalIgnoreCase));
        if (stored is not null)
        {
            stored.CurrentValue = newValue;
            SaveTunables(project, doc);
        }
    }

    public static string CreateSampleTunables(ModProjectEntry project)
    {
        EnsureWorkshopScaffold(project.WorkshopPath);
        string cfgRel = "mod_tunables.cfg";
        string cfgFull = Path.Combine(project.ModdedPath, cfgRel);
        if (!File.Exists(cfgFull))
        {
            Directory.CreateDirectory(project.ModdedPath);
            File.WriteAllText(cfgFull,
                "# Golem Mod Tunables Sample\nplayer_jump_height = 3.0\nenemy_damage_mult = 1.0\nenable_debug_hud = false\n");
        }

        var doc = new ModTunablesDocument
        {
            SchemaVersion = 1,
            Tunables =
            [
                new ModTunableDef
                {
                    Id = "player_jump_height",
                    Group = "Player",
                    Label = "Jump Height",
                    Description = "Sample numeric slider mapped to Modded/mod_tunables.cfg",
                    Type = "number",
                    File = cfgRel,
                    Binding = "key_value",
                    Key = "player_jump_height",
                    Min = 1.0,
                    Max = 12.0,
                    Step = 0.5,
                    DefaultValue = "3.0",
                    CurrentValue = "3.0"
                },
                new ModTunableDef
                {
                    Id = "enemy_damage_mult",
                    Group = "Combat",
                    Label = "Enemy Damage Multiplier",
                    Type = "number",
                    File = cfgRel,
                    Binding = "key_value",
                    Key = "enemy_damage_mult",
                    Min = 0.25,
                    Max = 5.0,
                    Step = 0.25,
                    DefaultValue = "1.0",
                    CurrentValue = "1.0"
                },
                new ModTunableDef
                {
                    Id = "enable_debug_hud",
                    Group = "Debug",
                    Label = "Enable Debug HUD",
                    Type = "bool",
                    File = cfgRel,
                    Binding = "key_value",
                    Key = "enable_debug_hud",
                    DefaultValue = "false",
                    CurrentValue = "false"
                }
            ]
        };
        SaveTunables(project, doc);
        return GetTunablesFilePath(project);
    }

    private static string? ResolveTunableFilePath(ModProjectEntry project, string relFile)
    {
        if (string.IsNullOrWhiteSpace(relFile)) return null;
        string norm = NormalizeRelPath(relFile);
        if (norm.StartsWith("workshop/", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveSafeUnderRoot(project.WorkshopPath, norm["workshop/".Length..]);
        }
        return ResolveSafeUnderRoot(project.ModdedPath, norm);
    }

    private static string? TryReadTunableValueFromFile(string fullPath, ModTunableDef t)
    {
        try
        {
            string text = File.ReadAllText(fullPath);
            string binding = (t.Binding ?? "key_value").Trim().ToLowerInvariant();
            if (binding == "json_path")
            {
                JsonNode? node = JsonNode.Parse(text);
                foreach (string seg in t.Key.Split('.', StringSplitOptions.RemoveEmptyEntries))
                {
                    node = node?[seg];
                }
                return node?.ToString();
            }
            if (binding == "regex" && !string.IsNullOrWhiteSpace(t.Pattern))
            {
                Match m = Regex.Match(text, t.Pattern, RegexOptions.Multiline);
                if (m.Success && m.Groups.Count > 1) return m.Groups[1].Value.Trim();
            }
            else
            {
                string escaped = Regex.Escape(t.Key);
                Match m = Regex.Match(text, $@"(?m)^\s*{escaped}\s*=\s*([^\r\n;#]+)");
                if (m.Success) return m.Groups[1].Value.Trim();
            }
        }
        catch { }
        return null;
    }

    private static string UpdateTunableText(string text, ModTunableDef t, string newValue)
    {
        string binding = (t.Binding ?? "key_value").Trim().ToLowerInvariant();
        if (binding == "json_path")
        {
            JsonNode root = JsonNode.Parse(text) ?? throw new InvalidDataException("Invalid JSON target file.");
            string[] segs = t.Key.Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length == 0) throw new InvalidOperationException("Tunable key path is empty.");
            JsonNode? cur = root;
            for (int i = 0; i < segs.Length - 1; i++)
            {
                cur = cur?[segs[i]];
            }
            if (cur is not JsonObject obj)
            {
                throw new KeyNotFoundException($"JSON path '{t.Key}' not found.");
            }
            obj[segs[^1]] = t.Type.ToLowerInvariant() switch
            {
                "bool" when bool.TryParse(newValue, out bool b) => JsonValue.Create(b),
                "int" when long.TryParse(newValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l) => JsonValue.Create(l),
                "number" when double.TryParse(newValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) => JsonValue.Create(d),
                _ => JsonValue.Create(newValue)
            };
            return root.ToJsonString(JsonOptions) + "\n";
        }

        if (binding == "regex" && !string.IsNullOrWhiteSpace(t.Pattern))
        {
            var rx = new Regex(t.Pattern, RegexOptions.Multiline);
            Match m = rx.Match(text);
            if (!m.Success || m.Groups.Count < 2)
            {
                throw new InvalidOperationException($"Pattern did not match tunable '{t.Label}' in '{t.File}'.");
            }
            Group g = m.Groups[1];
            return string.Concat(text.AsSpan(0, g.Index), newValue, text.AsSpan(g.Index + g.Length));
        }

        string escaped = Regex.Escape(t.Key);
        var kvRx = new Regex($@"(?m)^(\s*{escaped}\s*=\s*)([^\r\n;#]+)(.*)$");
        Match kvMatch = kvRx.Match(text);
        if (!kvMatch.Success)
        {
            throw new KeyNotFoundException($"Key '{t.Key}' not found in '{t.File}'.");
        }
        return kvRx.Replace(text, m => $"{m.Groups[1].Value}{newValue}{m.Groups[3].Value}", 1);
    }

    #endregion

    #region Private Helpers

    public static void EnsureWorkshopScaffold(string workshopPath)
    {
        Directory.CreateDirectory(workshopPath);
        Directory.CreateDirectory(Path.Combine(workshopPath, "src"));
        Directory.CreateDirectory(Path.Combine(workshopPath, "tools"));
        Directory.CreateDirectory(Path.Combine(workshopPath, "docs"));
        Directory.CreateDirectory(Path.Combine(workshopPath, SnapshotsDirName));
    }

    private static void MoveRetailFilesIntoVanillaSubdir(string workspaceRoot, string vanillaDir)
    {
        var protectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Vanilla", "Modded", "workshop", "decomp", ManifestFileName, "AGENTS.md"
        };

        foreach (string dir in Directory.GetDirectories(workspaceRoot))
        {
            string name = Path.GetFileName(dir);
            if (protectedNames.Contains(name)) continue;
            string dest = Path.Combine(vanillaDir, name);
            Directory.Move(dir, dest);
        }

        foreach (string file in Directory.GetFiles(workspaceRoot))
        {
            string name = Path.GetFileName(file);
            if (protectedNames.Contains(name)) continue;
            string dest = Path.Combine(vanillaDir, name);
            File.Move(file, dest, overwrite: true);
        }
    }

    private static void PopulateModdedFromVanilla(
        string vanillaDir,
        string moddedDir,
        bool useHardlinks,
        bool markVanillaReadOnly,
        Action<double>? onProgress = null,
        double startPct = 5.0,
        double endPct = 92.0)
    {
        Directory.CreateDirectory(moddedDir);
        foreach (string sub in Directory.GetDirectories(vanillaDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(vanillaDir, sub);
            Directory.CreateDirectory(Path.Combine(moddedDir, rel));
        }

        string[] files = Directory.GetFiles(vanillaDir, "*", SearchOption.AllDirectories);
        if (files.Length == 0)
        {
            onProgress?.Invoke(endPct);
            return;
        }

        long totalBytes = 0;
        if (!useHardlinks)
        {
            foreach (string f in files)
            {
                try
                {
                    totalBytes += new FileInfo(f).Length;
                }
                catch { }
            }
        }

        bool trackBytes = !useHardlinks && totalBytes > 0;
        byte[]? copyBuffer = trackBytes ? new byte[1024 * 1024] : null;
        long copiedBytes = 0;
        int doneFiles = 0;
        double span = Math.Max(0.0, endPct - startPct);
        var sw = Stopwatch.StartNew();
        long lastReportMs = -100;
        int lastReportedInt = -1;

        void EmitProgress(bool force = false)
        {
            if (onProgress is null) return;
            double fraction = trackBytes
                ? Math.Clamp((double)copiedBytes / totalBytes, 0.0, 1.0)
                : Math.Clamp((double)doneFiles / files.Length, 0.0, 1.0);
            double pct = startPct + span * fraction;
            int pctInt = (int)Math.Floor(pct);
            long elapsed = sw.ElapsedMilliseconds;
            if (force || pctInt > lastReportedInt || elapsed - lastReportMs >= 50)
            {
                lastReportedInt = pctInt;
                lastReportMs = elapsed;
                onProgress(pct);
            }
        }

        EmitProgress(force: true);

        foreach (string src in files)
        {
            string rel = Path.GetRelativePath(vanillaDir, src);
            string dst = Path.Combine(moddedDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);

            if (markVanillaReadOnly)
            {
                try
                {
                    FileAttributes attr = File.GetAttributes(src);
                    if ((attr & FileAttributes.ReadOnly) == 0)
                    {
                        File.SetAttributes(src, attr | FileAttributes.ReadOnly);
                    }
                }
                catch { }
            }

            if (useHardlinks && TryCreateHardLink(dst, src))
            {
                doneFiles++;
                EmitProgress();
                continue;
            }

            if (copyBuffer is not null)
            {
                CopyFileWithProgress(src, dst, copyBuffer, chunk =>
                {
                    copiedBytes += chunk;
                    EmitProgress();
                });
            }
            else
            {
                File.Copy(src, dst, overwrite: true);
            }

            try
            {
                FileAttributes dstAttr = File.GetAttributes(dst);
                if ((dstAttr & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(dst, dstAttr & ~FileAttributes.ReadOnly);
                }
            }
            catch { }

            doneFiles++;
            EmitProgress();
        }

        onProgress?.Invoke(endPct);
    }

    private static void CopyFileWithProgress(
        string src,
        string dst,
        byte[] buffer,
        Action<long> onChunkCopied)
    {
        DateTime lastWriteUtc = File.GetLastWriteTimeUtc(src);
        using (var srcStream = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read, buffer.Length, FileOptions.SequentialScan))
        using (var dstStream = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None, buffer.Length))
        {
            int read;
            while ((read = srcStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                dstStream.Write(buffer, 0, read);
                onChunkCopied(read);
            }
        }
        try
        {
            File.SetLastWriteTimeUtc(dst, lastWriteUtc);
        }
        catch { }
    }

    private static void RestoreFileFromVanilla(string vanillaFile, string moddedFile, bool useHardlinks)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(moddedFile)!);
        UnlinkOrDeleteFile(moddedFile, vanillaFile, useHardlinks);
        if (useHardlinks && TryCreateHardLink(moddedFile, vanillaFile))
        {
            return;
        }
        File.Copy(vanillaFile, moddedFile, overwrite: true);
        try
        {
            FileAttributes attr = File.GetAttributes(moddedFile);
            if ((attr & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(moddedFile, attr & ~FileAttributes.ReadOnly);
            }
        }
        catch { }
    }

    private static void UnlinkOrDeleteFile(string targetFile, string? vanillaCounterpart, bool keepVanillaReadOnly)
    {
        if (!File.Exists(targetFile)) return;
        try
        {
            FileAttributes attr = File.GetAttributes(targetFile);
            if ((attr & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(targetFile, attr & ~FileAttributes.ReadOnly);
            }
        }
        catch { }

        File.Delete(targetFile);

        if (keepVanillaReadOnly && !string.IsNullOrWhiteSpace(vanillaCounterpart) && File.Exists(vanillaCounterpart))
        {
            try
            {
                FileAttributes vAttr = File.GetAttributes(vanillaCounterpart);
                if ((vAttr & FileAttributes.ReadOnly) == 0)
                {
                    File.SetAttributes(vanillaCounterpart, vAttr | FileAttributes.ReadOnly);
                }
            }
            catch { }
        }
    }

    private static string? FindFirstChildDir(string root, string[] names)
    {
        foreach (string name in names)
        {
            string cand = Path.Combine(root, name);
            if (Directory.Exists(cand)) return cand;
        }
        return null;
    }

    private static string? FindDecompChildDir(string root)
    {
        string? direct = FindFirstChildDir(root, DecompDirNames);
        if (direct is not null) return direct;
        try
        {
            return Directory.GetDirectories(root)
                .FirstOrDefault(d => Path.GetFileName(d).EndsWith("-decomp", StringComparison.OrdinalIgnoreCase)
                    || Path.GetFileName(d).EndsWith("_decomp", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return null;
        }
    }

    private static string DetectOriginHint(string root, string? detectedDecomp)
    {
        if (Directory.Exists(Path.Combine(root, "native_port"))
            || Directory.Exists(Path.Combine(root, "PsyCross"))
            || (detectedDecomp is not null && Directory.Exists(Path.Combine(detectedDecomp, "include", "types"))))
        {
            return ModOriginIds.ConsolePort;
        }
        return ModOriginIds.Pc;
    }

    public static string? TryFindRecommendedExeRelative(string dir, string? titleHint = null)
    {
        try
        {
            PcGameScanResult scan = PcGameDeployService.ScanPcGameFolder(dir, titleHint);
            return scan.RecommendedExe?.RelativePath;
        }
        catch
        {
            return null;
        }
    }

    private static string ResolveManifestOrDefault(string root, string? raw, string defaultSubdir)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Path.Combine(root, defaultSubdir);
        string trimmed = raw.Trim();
        return Path.IsPathRooted(trimmed)
            ? Path.GetFullPath(trimmed)
            : Path.GetFullPath(Path.Combine(root, trimmed));
    }

    private static string ToPortablePath(string root, string path)
    {
        string fullRoot = WorkspaceRegistryService.NormalizePathKey(root) + Path.DirectorySeparatorChar;
        string fullPath = Path.GetFullPath(path);
        if (fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            return "./" + NormalizeRelPath(Path.GetRelativePath(root, fullPath));
        }
        return fullPath;
    }

    public static List<string> NormalizeBlueprintIds(IEnumerable<string>? ids)
        => (ids ?? [])
            .Select(id => (id ?? "").Trim().ToLowerInvariant())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static List<string> NormalizeScopeNotes(IEnumerable<string>? notes)
        => (notes ?? [])
            .Select(n => (n ?? "").Trim())
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static List<string> NormalizeTags(IEnumerable<string> tags)
        => tags
            .Select(t => (t ?? "").Trim())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static string BuildModId(string title, string workspaceRoot)
    {
        string raw = $"mod_{title}_{Path.GetFileName(workspaceRoot)}";
        var chars = raw.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray();
        string collapsed = Regex.Replace(new string(chars), "_+", "_").Trim('_');
        return string.IsNullOrWhiteSpace(collapsed) ? $"mod_{Guid.NewGuid():N}" : collapsed;
    }

    private static string SanitizeSlug(string name)
    {
        var chars = name.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray();
        string collapsed = Regex.Replace(new string(chars), "_+", "_").Trim('_');
        if (collapsed.Length > 36) collapsed = collapsed[..36].Trim('_');
        return string.IsNullOrWhiteSpace(collapsed) ? "snapshot" : collapsed;
    }

    private static string GetObjectBlobPath(string objectsDir, string sha256Hex)
    {
        string prefix = sha256Hex.Length >= 2 ? sha256Hex[..2] : "00";
        return Path.Combine(objectsDir, prefix, $"{sha256Hex}.gz");
    }

    private static string ComputeSha256Hex(string filePath)
    {
        using var sha = SHA256.Create();
        using FileStream fs = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 131072, FileOptions.SequentialScan);
        byte[] hash = sha.ComputeHash(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static bool FilesHaveSameContentsFast(string pathA, string pathB)
    {
        const int BufSize = 131072;
        using FileStream fsA = new(pathA, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, BufSize, FileOptions.SequentialScan);
        using FileStream fsB = new(pathB, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, BufSize, FileOptions.SequentialScan);
        if (fsA.Length != fsB.Length) return false;
        if (fsA.Length == 0) return true;

        byte[] bufA = new byte[BufSize];
        byte[] bufB = new byte[BufSize];
        while (true)
        {
            int readA = fsA.Read(bufA, 0, BufSize);
            if (readA == 0)
            {
                return fsB.Read(bufB, 0, 1) == 0;
            }
            int readBTotal = 0;
            while (readBTotal < readA)
            {
                int n = fsB.Read(bufB, readBTotal, readA - readBTotal);
                if (n == 0) return false;
                readBTotal += n;
            }
            if (!bufA.AsSpan(0, readA).SequenceEqual(bufB.AsSpan(0, readA)))
            {
                return false;
            }
        }
    }

    public static string NormalizeRelPath(string rel)
        => (rel ?? "").Replace('\\', '/').TrimStart('.', '/');

    private static string ResolveSafeUnderRoot(string root, string rel)
    {
        string fullRoot = WorkspaceRegistryService.NormalizePathKey(root);
        string combined = Path.GetFullPath(Path.Combine(fullRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
        string prefix = fullRoot + Path.DirectorySeparatorChar;
        if (!combined.Equals(fullRoot, StringComparison.OrdinalIgnoreCase)
            && !combined.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Path escapes mod root: {rel}");
        }
        return combined;
    }

    private static void WriteJsonAtomic<T>(string path, T obj)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + $".{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(obj, JsonOptions) + "\n");
        File.Move(tmp, path, overwrite: true);
    }

    #endregion

    #region Self-Test

    public static void RunSelfTest()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"golem_mod_selftest_{Guid.NewGuid():N}");
        try
        {
            string hubRoot = Path.Combine(tempRoot, "hub");
            string rawGameDir = Path.Combine(tempRoot, "RawGame");
            string userDataDir = Path.Combine(rawGameDir, "User Data");
            Directory.CreateDirectory(hubRoot);
            Directory.CreateDirectory(rawGameDir);
            Directory.CreateDirectory(userDataDir);

            // Minimal valid PE header so ScanPcGameFolder detects Game.exe
            byte[] stubExe = new byte[128];
            stubExe[0] = (byte)'M';
            stubExe[1] = (byte)'Z';
            stubExe[0x3C] = 0x40;
            stubExe[0x40] = (byte)'P';
            stubExe[0x41] = (byte)'E';
            stubExe[0x44] = 0x4C;
            stubExe[0x45] = 0x01;
            File.WriteAllBytes(Path.Combine(rawGameDir, "Game.exe"), stubExe);
            File.WriteAllText(Path.Combine(rawGameDir, "player.cfg"), "jump_height = 3\n");
            File.WriteAllText(Path.Combine(rawGameDir, "assets.pak"), "VANILLA_PAK_BYTES");

            // Test 1: InspectModFolder on raw install
            ModFolderInspection rawInsp = InspectModFolder(rawGameDir);
            if (rawInsp.LayoutKind != ModFolderLayoutKind.RawInstall)
            {
                throw new InvalidOperationException($"Expected RawInstall, got {rawInsp.LayoutKind}");
            }

            var registry = new WorkspaceRegistryService(hubRoot);

            // Test 2: WrapInPlace with Hardlink mode if NTFS, else Full Copy (and verify progress reports)
            bool wantHardlinks = AreOnSameNtfsVolume(rawGameDir, rawGameDir);
            var progressReports = new List<double>();
            ModProjectEntry mod = ConnectOrPrepareModProject(registry, new ModPrepareRequest
            {
                SourceFolderPath = rawGameDir,
                DestinationWorkspaceRoot = rawGameDir,
                Title = "SelfTest Game",
                Origin = ModOriginIds.Pc,
                Platform = PlatformIds.Pc,
                Status = ModStatusIds.Active,
                Tags = ["Action", "QoL"],
                SetupMode = ModSetupMode.WrapInPlace,
                UseHardlinks = wantHardlinks
            }, pct => progressReports.Add(pct));

            if (progressReports.Count < 2 || progressReports[^1] != 100.0)
            {
                throw new InvalidOperationException($"Expected >=2 progress reports ending at 100, got count={progressReports.Count}, last={(progressReports.Count > 0 ? progressReports[^1] : -1)}");
            }
            for (int pi = 1; pi < progressReports.Count; pi++)
            {
                if (progressReports[pi] < progressReports[pi - 1])
                {
                    throw new InvalidOperationException($"Progress went backwards: {progressReports[pi - 1]} -> {progressReports[pi]}");
                }
            }

            if (!Directory.Exists(mod.VanillaPath) || !Directory.Exists(mod.ModdedPath) || !Directory.Exists(mod.WorkshopPath))
            {
                throw new InvalidOperationException("WrapInPlace did not create Vanilla/Modded/workshop.");
            }
            if (!File.Exists(Path.Combine(rawGameDir, ManifestFileName)) || !File.Exists(Path.Combine(rawGameDir, "AGENTS.md")))
            {
                throw new InvalidOperationException("WrapInPlace did not write .golem_mod.json / AGENTS.md.");
            }

            // Re-inspect structured folder
            ModFolderInspection structInsp = InspectModFolder(rawGameDir);
            if (structInsp.LayoutKind != ModFolderLayoutKind.GolemManifest)
            {
                throw new InvalidOperationException($"Expected GolemManifest after wrap, got {structInsp.LayoutKind}");
            }

            // Test 3: Live diff ignores User Data/*.sav and detects Added + Modified
            Directory.CreateDirectory(Path.Combine(mod.ModdedPath, "User Data"));
            File.WriteAllText(Path.Combine(mod.ModdedPath, "User Data", "save1.sav"), "PLAYER_SAVE_1");
            WriteEditableTextFileSafe(mod, Path.Combine(mod.ModdedPath, "player.cfg"), "jump_height = 5\n");
            File.WriteAllText(Path.Combine(mod.ModdedPath, "new_script.lua"), "print('hi')\n");

            // Ensure Vanilla player.cfg stayed untouched even under hardlink mode
            if (!File.ReadAllText(Path.Combine(mod.VanillaPath, "player.cfg")).Contains("jump_height = 3", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Vanilla/player.cfg was mutated by WriteEditableTextFileSafe!");
            }

            ModDiffSummary diff1 = ComputeLiveDiff(mod);
            if (diff1.TotalChangedCount != 2 || diff1.ModifiedCount != 1 || diff1.AddedCount != 1)
            {
                throw new InvalidOperationException($"Expected 2 changes (1 mod, 1 add), got total={diff1.TotalChangedCount}, mod={diff1.ModifiedCount}, add={diff1.AddedCount}");
            }

            // Test 4: Snapshots + deduplication + rollback + User Data preservation
            ModSnapshotManifest snap1 = CreateSnapshot(registry, mod, "Jump 5");
            WriteEditableTextFileSafe(mod, Path.Combine(mod.ModdedPath, "player.cfg"), "jump_height = 99\n");
            ModSnapshotManifest snap2 = CreateSnapshot(registry, mod, "Jump 99");
            ModSnapshotStoreStats storeStats = GetSnapshotStoreStats(mod);
            if (storeStats.SnapshotCount != 2 || storeStats.BlobCount != 3)
            {
                throw new InvalidOperationException($"Expected 2 snapshots & 3 deduplicated blobs (lua + cfg v1 + cfg v2), got snaps={storeStats.SnapshotCount}, blobs={storeStats.BlobCount}");
            }

            RestoreSnapshot(mod, snap1.Id);
            string restoredCfg = File.ReadAllText(Path.Combine(mod.ModdedPath, "player.cfg"));
            string preservedSave = File.ReadAllText(Path.Combine(mod.ModdedPath, "User Data", "save1.sav"));
            if (!restoredCfg.Contains("jump_height = 5", StringComparison.Ordinal) || preservedSave != "PLAYER_SAVE_1")
            {
                throw new InvalidOperationException("RestoreSnapshot failed to revert player.cfg or preserve User Data/save1.sav.");
            }

            // Test 5: Consolidate snapshots + blob GC
            ModSnapshotConsolidateResult cons = ConsolidateSnapshots(registry, mod, "Clean Milestone");
            ModSnapshotStoreStats afterCons = GetSnapshotStoreStats(mod);
            if (!cons.Success || cons.DeletedSnapshots != 2 || afterCons.SnapshotCount != 1 || afterCons.BlobCount != 2)
            {
                throw new InvalidOperationException($"Consolidate failed: delSnaps={cons.DeletedSnapshots}, snaps={afterCons.SnapshotCount}, blobs={afterCons.BlobCount}");
            }

            // Test 6: Clean delta export ZIP
            string exportZip = Path.Combine(tempRoot, "out", "selftest_mod.zip");
            (int zipCount, _, _) = ExportCleanModZip(mod, exportZip);
            if (zipCount != 2 || !File.Exists(exportZip))
            {
                throw new InvalidOperationException($"Expected 2 files in clean mod zip, got {zipCount}");
            }
            using (ZipArchive za = ZipFile.OpenRead(exportZip))
            {
                var names = za.Entries.Select(e => e.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (!names.Contains("player.cfg") || !names.Contains("new_script.lua") || names.Contains("assets.pak") || names.Contains("User Data/save1.sav"))
                {
                    throw new InvalidOperationException($"Export zip contents incorrect: {string.Join(", ", names)}");
                }
            }

            // Test 7: Tunables load & apply
            var tunDoc = new ModTunablesDocument
            {
                Tunables =
                [
                    new ModTunableDef
                    {
                        Id = "jump_height",
                        Group = "Player",
                        Label = "Jump Height",
                        Type = "number",
                        File = "player.cfg",
                        Binding = "key_value",
                        Key = "jump_height",
                        Min = 1,
                        Max = 20,
                        Step = 1,
                        DefaultValue = "3"
                    }
                ]
            };
            SaveTunables(mod, tunDoc);
            ModTunablesDocument loadedTun = LoadTunables(mod);
            if (loadedTun.Tunables[0].CurrentValue != "5")
            {
                throw new InvalidOperationException($"Expected tunable CurrentValue '5', got '{loadedTun.Tunables[0].CurrentValue}'");
            }
            ApplyTunableValue(mod, loadedTun.Tunables[0], "8");
            if (!File.ReadAllText(Path.Combine(mod.ModdedPath, "player.cfg")).Contains("jump_height = 8", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("ApplyTunableValue did not update player.cfg.");
            }

            // Test 8: Single-dir dual-layer port/mods/mods_manifest.json diff detection
            string dualRoot = Path.Combine(tempRoot, "DualPort");
            Directory.CreateDirectory(Path.Combine(dualRoot, "port", "mods"));
            File.WriteAllText(Path.Combine(dualRoot, "port", "hook_bridge.cpp"), "// hook\n");
            File.WriteAllText(Path.Combine(dualRoot, "port", "mods", "custom_mods.cpp"), "// mod\n");
            File.WriteAllText(Path.Combine(dualRoot, "port", "mods", "mods_manifest.json"), """
                {
                  "schema_version": 1,
                  "mods": [
                    { "id": "test_mod", "files": [ "port/mods/custom_mods.cpp", "port/hook_bridge.cpp" ] }
                  ]
                }
                """);
            var dualMod = new ModProjectEntry
            {
                Id = "selftest_dual",
                Title = "DualPort",
                Origin = ModOriginIds.ConsolePort,
                Platform = PlatformIds.N64,
                WorkspaceRoot = dualRoot,
                VanillaPath = dualRoot,
                ModdedPath = dualRoot,
                WorkshopPath = Path.Combine(dualRoot, "port", "mods")
            };
            ModDiffSummary dualDiff = ComputeLiveDiff(dualMod);
            if (!string.Equals(dualDiff.DiffSource, "Mod Layer", StringComparison.Ordinal)
                || dualDiff.TotalChangedCount != 3
                || dualDiff.AddedCount != 2
                || dualDiff.ModifiedCount != 1)
            {
                throw new InvalidOperationException(
                    $"Expected Mod Layer diff (3 total = 2 add + 1 mod), got src='{dualDiff.DiffSource}', total={dualDiff.TotalChangedCount}, add={dualDiff.AddedCount}, mod={dualDiff.ModifiedCount}");
            }

            // Test 9: Siloed <PortRoot>/mods/ A->Z load order discovery & settings.json toggle sync
            string siloRoot = Path.Combine(tempRoot, "SiloPort");
            Directory.CreateDirectory(Path.Combine(siloRoot, "mods", "Z_override"));
            Directory.CreateDirectory(Path.Combine(siloRoot, "mods", "a_base"));
            File.WriteAllText(Path.Combine(siloRoot, "mods", "a_base", "mod.json"), "{\"id\":\"base_mod\",\"name\":\"Base Mod\"}");
            File.WriteAllText(Path.Combine(siloRoot, "mods", "Z_override", "mod.json"), "{\"id\":\"z_mod\",\"name\":\"Z Override\"}");
            List<SiloedModEntry> discovered = DiscoverSiloedMods(siloRoot);
            if (discovered.Count != 2
                || !string.Equals(discovered[0].FolderName, "a_base", StringComparison.Ordinal)
                || !string.Equals(discovered[1].FolderName, "Z_override", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("DiscoverSiloedMods failed A->Z load ordering.");
            }
            SetSiloedModEnabled(siloRoot, "a_base", false);
            List<SiloedModEntry> afterDisable = DiscoverSiloedMods(siloRoot);
            if (afterDisable[0].Enabled || !afterDisable[1].Enabled)
            {
                throw new InvalidOperationException("SetSiloedModEnabled did not persist disabled_folders in settings.json.");
            }

            // Test 10: Dismissing staleness stays suppressed across arbitrary days until a change occurs
            DateTime oldTime = DateTime.UtcNow.AddDays(-30);
            var staleDiff = new ModDiffSummary
            {
                AddedCount = 2,
                ModifiedCount = 1,
                DeletedCount = 0,
                TotalChangedCount = 3,
                TotalChangedBytes = 4096,
                LatestEditUtc = oldTime.AddDays(-1)
            };
            var staleProj = new ModProjectEntry
            {
                Id = "staleness_test",
                Title = "Staleness Test",
                AddedAtUtc = oldTime.ToString("O"),
                StalenessDismissedUtc = oldTime.ToString("O"),
                StalenessDismissedFingerprint = BuildStalenessFingerprint(staleDiff)
            };
            if (CheckStaleness(staleProj, staleDiff, thresholdDays: 3).IsStale)
            {
                throw new InvalidOperationException("CheckStaleness should remain dismissed indefinitely while diff is unchanged.");
            }
            var changedDiff = new ModDiffSummary
            {
                AddedCount = 3,
                ModifiedCount = 1,
                DeletedCount = 0,
                TotalChangedCount = 4,
                TotalChangedBytes = 5120,
                LatestEditUtc = DateTime.UtcNow
            };
            if (!CheckStaleness(staleProj, changedDiff, thresholdDays: 3).IsStale)
            {
                throw new InvalidOperationException("CheckStaleness should re-trigger once a new change occurs after dismiss.");
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempRoot))
                {
                    foreach (string f in Directory.EnumerateFiles(tempRoot, "*", SearchOption.AllDirectories))
                    {
                        try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
                    }
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
            catch { }
        }
    }

    #endregion
}
