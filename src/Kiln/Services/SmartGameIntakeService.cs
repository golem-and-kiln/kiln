using System.Text.Json;
using DecompObserver.Models;

namespace DecompObserver.Services;

public enum SmartGameIntakeKind
{
    SinglePcGame,
    SingleRom,
    ModProject,
    CommunityPort,
    DecompProject,
    Collection,
    Unrecognized
}

public sealed class SmartGameIntakePlan
{
    public SmartGameIntakeKind Kind { get; init; }
    public string ResolvedFolder { get; init; } = "";
    public string? PickedFile { get; init; }
    public string SuggestedTitle { get; init; } = "";
    public string DetectedPlatform { get; init; } = PlatformIds.Pc;
    public string KindBadgeLabel { get; init; } = "";
    public string SummaryNote { get; init; } = "";

    public PcGameScanResult? PcGameScan { get; init; }
    public string? PreferredExeRelative { get; init; }
    public DiscoveredRomCandidate? RomCandidate { get; init; }
    public ModFolderInspection? ModInspection { get; init; }
    public CommunityPortInspection? CommunityPortInspection { get; init; }
    public FolderInspectionResult? DecompInspection { get; init; }
    public SmartGameFolderScanResult? CollectionScan { get; init; }
}

public sealed record SmartGameIntakeOutcome(
    string Title,
    string Platform,
    string GameKey,
    string KindLabel);

public static class SmartGameIntakeService
{
    private static readonly HashSet<string> RomFileExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".z64", ".v64", ".n64", ".iso", ".chd", ".cue", ".bin", ".img", ".mdf"
    };

    private static readonly HashSet<string> BinarySubfolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "bin32", "bin64", "x64", "x86", "win32", "win64", "system", "out", "build", "release", "binaries", "exe"
    };

    public static (string ResolvedFolder, string? PickedFile, string? ExplicitRomFile) ResolvePickedPath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            throw new ArgumentException("Selected path cannot be empty.", nameof(rawPath));
        }

        string full = Path.GetFullPath(rawPath.Trim().Trim('"'));
        if (Directory.Exists(full))
        {
            return (full, null, null);
        }

        if (!File.Exists(full))
        {
            throw new FileNotFoundException("Selected file or folder does not exist.", full);
        }

        string parentDir = Path.GetDirectoryName(full) ?? full;
        string ext = Path.GetExtension(full);
        if (RomFileExts.Contains(ext))
        {
            bool parentLooksLikePcGame = string.Equals(ext, ".bin", StringComparison.OrdinalIgnoreCase)
                && HasTopLevelExe(parentDir);
            if (!parentLooksLikePcGame)
            {
                return (parentDir, full, full);
            }
        }

        string folder = AscendToGameFolderRoot(parentDir);
        return (folder, full, null);
    }

    public static SmartGameIntakePlan Extrapolate(
        string rawPath,
        WorkspaceRegistryService registry,
        IReadOnlyList<ReferenceLibraryEntry>? references = null,
        IReadOnlyList<ResolvedProjectRecord>? existingProjects = null)
    {
        (string resolvedFolder, string? pickedFile, string? explicitRomFile) = ResolvePickedPath(rawPath);
        GolemWorkspaceConfig cfg = registry.LoadConfigReadOnly();

        // 1. Explicit console ROM/disc file selected by the user
        if (!string.IsNullOrWhiteSpace(explicitRomFile))
        {
            RomFolderScanResult romScan = WorkspaceRegistryService.ScanRomsFolder(resolvedFolder, cfg, recursive: false);
            DiscoveredRomCandidate? matchedRom = MatchExplicitRomCandidate(romScan.Candidates, explicitRomFile);
            if (matchedRom is not null)
            {
                return new SmartGameIntakePlan
                {
                    Kind = SmartGameIntakeKind.SingleRom,
                    ResolvedFolder = resolvedFolder,
                    PickedFile = pickedFile,
                    SuggestedTitle = matchedRom.RomName,
                    DetectedPlatform = matchedRom.DetectedPlatform,
                    KindBadgeLabel = "ROM",
                    SummaryNote = $"Linked {matchedRom.FileName} ({matchedRom.DetectedPlatform.ToUpperInvariant()})",
                    RomCandidate = matchedRom
                };
            }
        }

        // 2. Existing Golem Mod workspace or Vanilla/Modded split workspace
        ModFolderInspection modInsp = ModWorkspaceService.InspectModFolder(resolvedFolder);
        if (modInsp.LayoutKind is ModFolderLayoutKind.GolemManifest or ModFolderLayoutKind.StructuredExisting)
        {
            return new SmartGameIntakePlan
            {
                Kind = SmartGameIntakeKind.ModProject,
                ResolvedFolder = resolvedFolder,
                PickedFile = pickedFile,
                SuggestedTitle = modInsp.SuggestedTitle,
                DetectedPlatform = modInsp.SuggestedPlatform,
                KindBadgeLabel = "Mod Project",
                SummaryNote = $"Registered mod workspace ({modInsp.LayoutKind})",
                ModInspection = modInsp
            };
        }

        // 3. Community PC Port / Recomp (strong upstream/SDK/contract signals only)
        CommunityPortInspection portInsp = CommunityPortService.InspectPortFolder(resolvedFolder, references, existingProjects);
        bool strongCommunityPort = !string.IsNullOrWhiteSpace(portInsp.DetectedUpstreamUrl)
            || portInsp.DefaultContract is not null
            || (string.Equals(portInsp.SuggestedTier, CommunityPortTierIds.OfficialSdk, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(portInsp.DetectedModLoadDir))
            || !string.IsNullOrWhiteSpace(portInsp.MatchedDecompPath);

        if (strongCommunityPort)
        {
            return new SmartGameIntakePlan
            {
                Kind = SmartGameIntakeKind.CommunityPort,
                ResolvedFolder = resolvedFolder,
                PickedFile = pickedFile,
                SuggestedTitle = portInsp.SuggestedTitle,
                DetectedPlatform = portInsp.SuggestedPlatform,
                KindBadgeLabel = "Community Port",
                SummaryNote = $"Registered community port ({portInsp.SuggestedTier})",
                CommunityPortInspection = portInsp
            };
        }

        // 4. Existing non-PC Golem Decomp project (golem.project.json or strong semantic/decomp layout)
        FolderInspectionResult decompInsp = WorkspaceRegistryService.InspectFolder(resolvedFolder);
        bool isDecompProject = !string.IsNullOrWhiteSpace(decompInsp.ExistingManifestPath)
            || (string.Equals(decompInsp.PlatformConfidence, "high", StringComparison.OrdinalIgnoreCase)
                && (decompInsp.SlotStatus.HasDecomp || decompInsp.SlotStatus.HasProgress || decompInsp.SlotStatus.HasRecomp)
                && !string.Equals(decompInsp.DetectedPlatform, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase));

        if (isDecompProject)
        {
            return new SmartGameIntakePlan
            {
                Kind = SmartGameIntakeKind.DecompProject,
                ResolvedFolder = resolvedFolder,
                PickedFile = pickedFile,
                SuggestedTitle = decompInsp.SuggestedTitle,
                DetectedPlatform = decompInsp.DetectedPlatform,
                KindBadgeLabel = "Decomp Project",
                SummaryNote = $"Connected {decompInsp.DetectedPlatform.ToUpperInvariant()} decomp workspace",
                DecompInspection = decompInsp
            };
        }

        // 5. Smart PC game + ROM scan (auto-recurse once if non-recursive scan found nothing inside a parent folder)
        SmartGameFolderScanResult smartScan = WorkspaceRegistryService.ScanGamesFolderSmart(resolvedFolder, cfg);
        if (smartScan.RomCandidates.Count == 0
            && smartScan.PcGameCandidates.Count == 0
            && smartScan.HadSubdirectories
            && !smartScan.RecursiveUsed)
        {
            smartScan = WorkspaceRegistryService.ScanGamesFolderSmart(resolvedFolder, cfg, recursiveOverride: true);
        }

        if (smartScan.PcGameCandidates.Count == 1 && smartScan.RomCandidates.Count == 0)
        {
            PcGameScanResult pcScan = smartScan.PcGameCandidates[0].ScanResult;
            string? preferredExeRel = ResolvePickedExeRelative(pcScan, pickedFile);
            return new SmartGameIntakePlan
            {
                Kind = SmartGameIntakeKind.SinglePcGame,
                ResolvedFolder = pcScan.InstallDir,
                PickedFile = pickedFile,
                SuggestedTitle = pcScan.SuggestedTitle,
                DetectedPlatform = PlatformIds.Pc,
                KindBadgeLabel = "PC Game",
                SummaryNote = $"Linked PC game ({pcScan.SuggestedTitle})",
                PcGameScan = pcScan,
                PreferredExeRelative = preferredExeRel
            };
        }

        if (smartScan.RomCandidates.Count == 1 && smartScan.PcGameCandidates.Count == 0)
        {
            DiscoveredRomCandidate rom = smartScan.RomCandidates[0];
            return new SmartGameIntakePlan
            {
                Kind = SmartGameIntakeKind.SingleRom,
                ResolvedFolder = Path.GetDirectoryName(rom.FullPath) ?? resolvedFolder,
                PickedFile = pickedFile,
                SuggestedTitle = rom.RomName,
                DetectedPlatform = rom.DetectedPlatform,
                KindBadgeLabel = "ROM",
                SummaryNote = $"Linked {rom.FileName} ({rom.DetectedPlatform.ToUpperInvariant()})",
                RomCandidate = rom
            };
        }

        if (smartScan.RomCandidates.Count + smartScan.PcGameCandidates.Count >= 1)
        {
            return new SmartGameIntakePlan
            {
                Kind = SmartGameIntakeKind.Collection,
                ResolvedFolder = resolvedFolder,
                PickedFile = pickedFile,
                SuggestedTitle = Path.GetFileName(resolvedFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                KindBadgeLabel = "Collection",
                SummaryNote = $"Found {smartScan.PcGameCandidates.Count} PC game(s) and {smartScan.RomCandidates.Count} ROM(s)",
                CollectionScan = smartScan
            };
        }

        return new SmartGameIntakePlan
        {
            Kind = SmartGameIntakeKind.Unrecognized,
            ResolvedFolder = resolvedFolder,
            PickedFile = pickedFile,
            SuggestedTitle = Path.GetFileName(resolvedFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
            KindBadgeLabel = "Unknown",
            SummaryNote = $"No supported game executables, ROMs, mod workspaces, or decomp projects found in '{resolvedFolder}'."
        };
    }

    public static SmartGameIntakeOutcome ApplySinglePlan(WorkspaceRegistryService registry, SmartGameIntakePlan plan)
    {
        switch (plan.Kind)
        {
            case SmartGameIntakeKind.SinglePcGame:
            {
                PcGameScanResult scan = plan.PcGameScan
                    ?? throw new InvalidOperationException("Missing PC game scan payload.");
                PcBinaryCandidate mainExe = (!string.IsNullOrWhiteSpace(plan.PreferredExeRelative)
                    ? scan.CandidateExes.FirstOrDefault(c =>
                        string.Equals(NormalizeRel(c.RelativePath), NormalizeRel(plan.PreferredExeRelative), StringComparison.OrdinalIgnoreCase))
                    : null)
                    ?? scan.RecommendedExe
                    ?? scan.CandidateExes[0];

                List<PcBinaryCandidate> siblingDlls = PcGameDeployService.DiscoverSiblingDlls(scan.InstallDir, mainExe.RelativePath);
                var selectedBins = new List<string> { mainExe.RelativePath };
                selectedBins.AddRange(siblingDlls.Where(d => d.SelectedByDefault).Select(d => d.RelativePath));

                ConnectedRomEntry connected = registry.ConnectPcGameFolder(
                    scan.InstallDir,
                    plan.SuggestedTitle,
                    mainExe.RelativePath,
                    selectedBins);
                return new SmartGameIntakeOutcome(
                    connected.Title,
                    PlatformIds.Pc,
                    GameLibraryService.BuildGameKey(connected.Title),
                    plan.KindBadgeLabel);
            }

            case SmartGameIntakeKind.SingleRom:
            {
                DiscoveredRomCandidate rom = plan.RomCandidate
                    ?? throw new InvalidOperationException("Missing ROM candidate payload.");
                string sourceDir = Path.GetDirectoryName(rom.FullPath) ?? plan.ResolvedFolder;
                List<ConnectedRomEntry> linked = registry.LinkRomsInPlace(sourceDir, [rom]);
                ConnectedRomEntry entry = linked[0];
                return new SmartGameIntakeOutcome(
                    entry.Title,
                    entry.Platform,
                    GameLibraryService.BuildGameKey(entry.Title),
                    plan.KindBadgeLabel);
            }

            case SmartGameIntakeKind.ModProject:
            {
                ModFolderInspection insp = plan.ModInspection
                    ?? throw new InvalidOperationException("Missing mod inspection payload.");
                ModProjectEntry mod = ModWorkspaceService.ConnectOrPrepareModProject(registry, new ModPrepareRequest
                {
                    SourceFolderPath = insp.RootPath,
                    DestinationWorkspaceRoot = insp.RootPath,
                    Title = insp.SuggestedTitle,
                    Origin = insp.SuggestedOrigin,
                    Platform = insp.SuggestedPlatform,
                    SetupMode = ModSetupMode.AdoptExisting,
                    UseHardlinks = false,
                    CreateWorkshopDirs = true,
                    VanillaPathOverride = insp.DetectedVanillaPath,
                    ModdedPathOverride = insp.DetectedModdedPath,
                    WorkshopPathOverride = insp.DetectedWorkshopPath,
                    DecompPathOverride = insp.DetectedDecompPath,
                    ExeRelativeOverride = insp.DetectedExeRelative
                });
                string lookupTitle = !string.IsNullOrWhiteSpace(mod.SourceProjectTitle) ? mod.SourceProjectTitle : mod.Title;
                return new SmartGameIntakeOutcome(
                    mod.Title,
                    mod.Platform,
                    GameLibraryService.BuildGameKey(lookupTitle),
                    plan.KindBadgeLabel);
            }

            case SmartGameIntakeKind.CommunityPort:
            {
                CommunityPortInspection insp = plan.CommunityPortInspection
                    ?? throw new InvalidOperationException("Missing community port inspection payload.");
                CommunityPortEntry saved = CommunityPortService.SaveCommunityPort(registry, new CommunityPortEntry
                {
                    Title = insp.SuggestedTitle,
                    Platform = insp.SuggestedPlatform,
                    InstallPath = insp.RootPath,
                    SourceRepoPath = insp.DetectedSourceRepoPath,
                    UpstreamUrl = insp.DetectedUpstreamUrl,
                    ExeRelativePath = insp.DetectedExeRelative,
                    PortTier = insp.SuggestedTier,
                    RecompEngine = insp.DetectedEngine,
                    ModLoadDirectory = insp.DetectedModLoadDir,
                    AttachedDecompPath = insp.MatchedDecompPath,
                    DefaultContract = insp.DefaultContract
                });
                return new SmartGameIntakeOutcome(
                    saved.Title,
                    saved.Platform,
                    GameLibraryService.BuildGameKey(saved.Title),
                    plan.KindBadgeLabel);
            }

            case SmartGameIntakeKind.DecompProject:
            {
                FolderInspectionResult insp = plan.DecompInspection
                    ?? throw new InvalidOperationException("Missing decomp inspection payload.");
                ConnectedProjectEntry conn = registry.ConnectProject(new ConnectedProjectEntry
                {
                    Title = insp.SuggestedTitle,
                    Platform = insp.DetectedPlatform,
                    RootPath = insp.RootPath,
                    Mode = insp.SuggestedMode,
                    WriteLocalManifest = string.IsNullOrWhiteSpace(insp.ExistingManifestPath),
                    Slots = insp.DetectedSlots
                });
                return new SmartGameIntakeOutcome(
                    conn.Title,
                    conn.Platform,
                    GameLibraryService.BuildGameKey(conn.Title),
                    plan.KindBadgeLabel);
            }

            default:
                throw new InvalidOperationException($"Cannot apply single-game plan of kind '{plan.Kind}'.");
        }
    }

    private static DiscoveredRomCandidate? MatchExplicitRomCandidate(
        IReadOnlyList<DiscoveredRomCandidate> candidates,
        string explicitRomFullPath)
    {
        string normTarget = WorkspaceRegistryService.NormalizePathKey(explicitRomFullPath);
        foreach (DiscoveredRomCandidate cand in candidates)
        {
            if (string.Equals(WorkspaceRegistryService.NormalizePathKey(cand.FullPath), normTarget, StringComparison.OrdinalIgnoreCase))
            {
                return cand;
            }
            if (cand.CompanionFiles.Any(cf =>
                string.Equals(WorkspaceRegistryService.NormalizePathKey(cf), normTarget, StringComparison.OrdinalIgnoreCase)))
            {
                return cand;
            }
        }
        return null;
    }

    private static string? ResolvePickedExeRelative(PcGameScanResult pcScan, string? pickedFile)
    {
        if (string.IsNullOrWhiteSpace(pickedFile)
            || !pickedFile.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string normPicked = WorkspaceRegistryService.NormalizePathKey(pickedFile);
        PcBinaryCandidate? match = pcScan.CandidateExes.FirstOrDefault(c =>
            string.Equals(WorkspaceRegistryService.NormalizePathKey(c.FullPath), normPicked, StringComparison.OrdinalIgnoreCase));
        return match?.RelativePath;
    }

    private static string AscendToGameFolderRoot(string startDir)
    {
        string current = Path.GetFullPath(startDir);
        for (int i = 0; i < 2; i++)
        {
            string name = Path.GetFileName(current.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            string? parent = Path.GetDirectoryName(current.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(parent) || IsSharedUserOrSystemFolder(parent))
            {
                break;
            }

            if (BinarySubfolderNames.Contains(name))
            {
                current = parent;
                continue;
            }

            if (string.Equals(name, "Vanilla", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Modded", StringComparison.OrdinalIgnoreCase))
            {
                bool hasVanilla = Directory.Exists(Path.Combine(parent, "Vanilla"));
                bool hasModded = Directory.Exists(Path.Combine(parent, "Modded"));
                if (hasVanilla && hasModded)
                {
                    current = parent;
                    continue;
                }
            }

            break;
        }
        return current;
    }

    private static bool IsSharedUserOrSystemFolder(string dir)
    {
        string norm = WorkspaceRegistryService.NormalizePathKey(dir);
        if (Path.GetDirectoryName(norm) is null)
        {
            return true;
        }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] blocked =
        [
            userProfile,
            Path.Combine(userProfile, "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        ];

        foreach (string b in blocked)
        {
            if (string.IsNullOrWhiteSpace(b)) continue;
            if (string.Equals(norm, WorkspaceRegistryService.NormalizePathKey(b), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasTopLevelExe(string dir)
    {
        try
        {
            return Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*.exe", SearchOption.TopDirectoryOnly).Any();
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizeRel(string rel)
        => rel.Replace('\\', '/').TrimStart('/');

    public static void RunSelfTest()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"golem_smart_intake_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            string golemRoot = Path.Combine(tempRoot, "golem");
            Directory.CreateDirectory(golemRoot);
            var registry = new WorkspaceRegistryService(golemRoot);
            registry.EnsureWorkingEnvironmentDirs();

            byte[] stubExe = new byte[128];
            stubExe[0] = (byte)'M';
            stubExe[1] = (byte)'Z';
            stubExe[0x3C] = 0x40;
            stubExe[0x40] = (byte)'P';
            stubExe[0x41] = (byte)'E';
            stubExe[0x44] = 0x4C;
            stubExe[0x45] = 0x01;

            // 1. Selecting an EXE inside Bin32/ ascends to MyPcGame/ and selects Bin32/Game.exe
            string pcRoot = Path.Combine(tempRoot, "MyPcGame");
            string pcBinDir = Path.Combine(pcRoot, "Bin32");
            Directory.CreateDirectory(pcBinDir);
            string pcExePath = Path.Combine(pcBinDir, "Game.exe");
            File.WriteAllBytes(pcExePath, stubExe);

            SmartGameIntakePlan pcPlan = Extrapolate(pcExePath, registry);
            if (pcPlan.Kind != SmartGameIntakeKind.SinglePcGame
                || !string.Equals(Path.GetFullPath(pcPlan.ResolvedFolder), Path.GetFullPath(pcRoot), StringComparison.OrdinalIgnoreCase)
                || !string.Equals(NormalizeRel(pcPlan.PreferredExeRelative ?? ""), "Bin32/Game.exe", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"SmartGameIntakeService PC EXE test failed: kind={pcPlan.Kind}, folder={pcPlan.ResolvedFolder}, exe={pcPlan.PreferredExeRelative}");
            }
            SmartGameIntakeOutcome pcOutcome = ApplySinglePlan(registry, pcPlan);
            if (pcOutcome.Platform != PlatformIds.Pc || pcOutcome.Title != "MyPcGame")
            {
                throw new InvalidOperationException($"SmartGameIntakeService PC apply failed: {pcOutcome}");
            }

            // 2. Selecting one .z64 inside a multi-ROM folder picks ONLY that ROM; selecting the folder detects Collection
            string romsDir = Path.Combine(tempRoot, "RomsFolder");
            Directory.CreateDirectory(romsDir);
            string romA = Path.Combine(romsDir, "AlphaGame.z64");
            string romB = Path.Combine(romsDir, "BetaGame.z64");
            File.WriteAllBytes(romA, new byte[4096]);
            File.WriteAllBytes(romB, new byte[4096]);

            SmartGameIntakePlan singleRomPlan = Extrapolate(romA, registry);
            if (singleRomPlan.Kind != SmartGameIntakeKind.SingleRom
                || singleRomPlan.RomCandidate is null
                || !string.Equals(singleRomPlan.RomCandidate.RomName, "AlphaGame", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"SmartGameIntakeService single ROM file test failed: kind={singleRomPlan.Kind}");
            }
            SmartGameIntakeOutcome romOutcome = ApplySinglePlan(registry, singleRomPlan);
            if (romOutcome.Platform != PlatformIds.N64 || romOutcome.Title != "AlphaGame")
            {
                throw new InvalidOperationException($"SmartGameIntakeService ROM apply failed: {romOutcome}");
            }

            SmartGameIntakePlan collPlan = Extrapolate(romsDir, registry);
            if (collPlan.Kind != SmartGameIntakeKind.Collection
                || collPlan.CollectionScan is null
                || collPlan.CollectionScan.RomCandidates.Count != 2)
            {
                throw new InvalidOperationException($"SmartGameIntakeService multi-ROM collection test failed: kind={collPlan.Kind}");
            }

            // 3. Selecting a file inside Modded/Bin32/ of a Vanilla+Modded workspace ascends to ModProject root
            string modRoot = Path.Combine(tempRoot, "MyModGame");
            Directory.CreateDirectory(Path.Combine(modRoot, "Vanilla"));
            Directory.CreateDirectory(Path.Combine(modRoot, "Modded", "Bin32"));
            File.WriteAllBytes(Path.Combine(modRoot, "Vanilla", "Game.exe"), stubExe);
            string modExe = Path.Combine(modRoot, "Modded", "Bin32", "Game.exe");
            File.WriteAllBytes(modExe, stubExe);

            SmartGameIntakePlan modPlan = Extrapolate(modExe, registry);
            if (modPlan.Kind != SmartGameIntakeKind.ModProject
                || !string.Equals(Path.GetFullPath(modPlan.ResolvedFolder), Path.GetFullPath(modRoot), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"SmartGameIntakeService ModProject test failed: kind={modPlan.Kind}, folder={modPlan.ResolvedFolder}");
            }
            SmartGameIntakeOutcome modOutcome = ApplySinglePlan(registry, modPlan);
            if (modOutcome.Title != "MyModGame")
            {
                throw new InvalidOperationException($"SmartGameIntakeService ModProject apply failed: {modOutcome}");
            }

            // 4. Selecting a folder with golem.project.json detects DecompProject
            string decompDir = Path.Combine(tempRoot, "MyDecomp");
            Directory.CreateDirectory(Path.Combine(decompDir, "decomp", "src"));
            File.WriteAllText(
                Path.Combine(decompDir, WorkspaceRegistryService.ManifestFileName),
                JsonSerializer.Serialize(new GolemProjectManifest
                {
                    Title = "MyDecomp",
                    Platform = PlatformIds.N64,
                    Mode = "semantic",
                    Slots = new ProjectSlotMap { Decomp = "decomp" }
                }));

            SmartGameIntakePlan decompPlan = Extrapolate(decompDir, registry);
            if (decompPlan.Kind != SmartGameIntakeKind.DecompProject || decompPlan.DetectedPlatform != PlatformIds.N64)
            {
                throw new InvalidOperationException($"SmartGameIntakeService DecompProject test failed: kind={decompPlan.Kind}");
            }
            SmartGameIntakeOutcome decompOutcome = ApplySinglePlan(registry, decompPlan);
            if (decompOutcome.Platform != PlatformIds.N64 || decompOutcome.Title != "MyDecomp")
            {
                throw new InvalidOperationException($"SmartGameIntakeService DecompProject apply failed: {decompOutcome}");
            }
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
