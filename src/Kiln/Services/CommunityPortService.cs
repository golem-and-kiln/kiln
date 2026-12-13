using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DecompObserver.Models;

namespace DecompObserver.Services;

/// <summary>
/// Inspects, registers, validates, and packages community PC ports/recomps (Official Mod SDK
/// and Bare-Bones Recomp workflows) plus declarative workshop/mod_contract.json contracts.
/// </summary>
public static class CommunityPortService
{
    public const string ContractFileName = "mod_contract.json";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly Regex GitHubUrlRegex = new(
        @"https?://github\.com/[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Dictionary<string, string[]> KnownPortAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["holyland"] = ["king's field iv", "kings field iv", "king's field 4", "kf4", "the ancient city"],
        ["2ship2harkinian"] = ["majora", "mm"],
        ["shipofharkinian"] = ["ocarina", "oot"],
        ["spaghetti"] = ["mario kart 64", "mk64"],
        ["starship"] = ["star fox 64", "sf64"],
        ["mercenaries-recompiled"] = ["mercenaries"]
    };

    public static List<CommunityPortEntry> GetCommunityPorts(WorkspaceRegistryService registry)
        => registry.LoadConfig().CommunityPorts.ToList();

    public static CommunityPortEntry SaveCommunityPort(WorkspaceRegistryService registry, CommunityPortEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Title))
        {
            throw new ArgumentException("Community port title is required.", nameof(entry));
        }
        if (string.IsNullOrWhiteSpace(entry.InstallPath))
        {
            throw new ArgumentException("Community port install path is required.", nameof(entry));
        }

        string fullInstall = Path.GetFullPath(entry.InstallPath.Trim().Trim('"'));
        string slug = PublishSanitizerService.GetGameSlug(entry.Title);
        string id = string.IsNullOrWhiteSpace(entry.Id) ? $"cport_{slug}" : entry.Id.Trim();
        string nowUtc = DateTime.UtcNow.ToString("O");

        GolemWorkspaceConfig cfg = registry.LoadConfig();
        int idx = cfg.CommunityPorts.FindIndex(p =>
            string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)
            || string.Equals(
                WorkspaceRegistryService.NormalizePathKey(p.InstallPath),
                WorkspaceRegistryService.NormalizePathKey(fullInstall),
                StringComparison.OrdinalIgnoreCase));

        if (idx >= 0)
        {
            entry.Id = cfg.CommunityPorts[idx].Id;
            entry.AddedAtUtc ??= cfg.CommunityPorts[idx].AddedAtUtc ?? nowUtc;
        }
        else
        {
            entry.Id = id;
            entry.AddedAtUtc ??= nowUtc;
        }

        entry.InstallPath = fullInstall;
        entry.SourceRepoPath = string.IsNullOrWhiteSpace(entry.SourceRepoPath)
            ? null
            : Path.GetFullPath(entry.SourceRepoPath.Trim().Trim('"'));
        entry.AttachedDecompPath = string.IsNullOrWhiteSpace(entry.AttachedDecompPath)
            ? null
            : Path.GetFullPath(entry.AttachedDecompPath.Trim().Trim('"'));
        entry.UpstreamUrl = string.IsNullOrWhiteSpace(entry.UpstreamUrl) ? null : entry.UpstreamUrl.Trim();
        entry.Platform = string.IsNullOrWhiteSpace(entry.Platform) ? PlatformIds.Pc : entry.Platform.Trim().ToLowerInvariant();
        entry.PortTier = string.IsNullOrWhiteSpace(entry.PortTier) ? CommunityPortTierIds.OfficialSdk : entry.PortTier.Trim().ToLowerInvariant();
        entry.UpdatedAtUtc = nowUtc;

        if (idx >= 0)
        {
            cfg.CommunityPorts[idx] = entry;
        }
        else
        {
            cfg.CommunityPorts.Add(entry);
        }

        registry.SaveConfig(cfg);
        return entry;
    }

    public static bool RemoveCommunityPort(WorkspaceRegistryService registry, string portId)
    {
        GolemWorkspaceConfig cfg = registry.LoadConfig();
        int removed = cfg.CommunityPorts.RemoveAll(p => string.Equals(p.Id, portId, StringComparison.OrdinalIgnoreCase));
        if (removed > 0)
        {
            registry.SaveConfig(cfg);
            return true;
        }
        return false;
    }

    public static CommunityPortInspection InspectPortFolder(
        string folderPath,
        IReadOnlyList<ReferenceLibraryEntry>? references = null,
        IReadOnlyList<ResolvedProjectRecord>? decomps = null)
    {
        string fullRoot = Path.GetFullPath(folderPath.Trim().Trim('"'));
        if (!Directory.Exists(fullRoot))
        {
            throw new DirectoryNotFoundException($"Folder does not exist: {fullRoot}");
        }

        string dirName = Path.GetFileName(fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(dirName)) dirName = fullRoot;

        var notes = new List<string>();
        string? upstreamUrl = TryDetectUpstreamUrl(fullRoot);
        string readmeText = ReadCappedFileText(Path.Combine(fullRoot, "README.md"), 65536);
        string combinedCorpus = $"{dirName}\n{upstreamUrl ?? ""}\n{readmeText}".ToLowerInvariant();

        List<string> topDirs = [];
        List<string> topFiles = [];
        try
        {
            topDirs = Directory.GetDirectories(fullRoot).Select(d => Path.GetFileName(d)).ToList();
            topFiles = Directory.GetFiles(fullRoot).Select(f => Path.GetFileName(f)).ToList();
        }
        catch { }

        string? modLoadDir = FindExistingDirName(topDirs, ["mods", "mod", "modding", "plugins", "addons", "Content/Mods"]);
        bool hasSdkDirs = topDirs.Any(d => d.Equals("mod_sdk", StringComparison.OrdinalIgnoreCase)
            || d.Equals("modding", StringComparison.OrdinalIgnoreCase));
        bool isHolyland = combinedCorpus.Contains("holyland", StringComparison.OrdinalIgnoreCase)
            || combinedCorpus.Contains(".hlmod", StringComparison.OrdinalIgnoreCase)
            || topFiles.Any(f => f.EndsWith(".hlmod", StringComparison.OrdinalIgnoreCase)
                || f.Contains("holyland", StringComparison.OrdinalIgnoreCase));
        bool isN64RecompPort = combinedCorpus.Contains("n64recomp", StringComparison.OrdinalIgnoreCase)
            || combinedCorpus.Contains(".nrm", StringComparison.OrdinalIgnoreCase)
            || topFiles.Any(f => f.Equals("mod.toml", StringComparison.OrdinalIgnoreCase));
        bool isShipPort = combinedCorpus.Contains(".otr", StringComparison.OrdinalIgnoreCase)
            || combinedCorpus.Contains(".o2r", StringComparison.OrdinalIgnoreCase)
            || combinedCorpus.Contains("harkinian", StringComparison.OrdinalIgnoreCase);

        bool hasModManifestHints = combinedCorpus.Contains("manifest.json", StringComparison.OrdinalIgnoreCase)
            || combinedCorpus.Contains("mod_manifest", StringComparison.OrdinalIgnoreCase)
            || combinedCorpus.Contains("mod support", StringComparison.OrdinalIgnoreCase)
            || combinedCorpus.Contains("modding api", StringComparison.OrdinalIgnoreCase);

        bool isOfficialSdk = isHolyland || isN64RecompPort || isShipPort || hasSdkDirs || (modLoadDir is not null && hasModManifestHints);

        bool isBareXboxRecomp = combinedCorpus.Contains("xboxrecomp", StringComparison.OrdinalIgnoreCase)
            || File.Exists(Path.Combine(fullRoot, "Build-From-Iso.ps1"))
            || File.Exists(Path.Combine(fullRoot, "Build-From-ISO.ps1"));
        bool isBarePs2Recomp = combinedCorpus.Contains("ps2recomp", StringComparison.OrdinalIgnoreCase);
        bool hasSourceLayout = File.Exists(Path.Combine(fullRoot, "CMakeLists.txt"))
            || topFiles.Any(f => f.EndsWith(".sln", StringComparison.OrdinalIgnoreCase))
            || Directory.Exists(Path.Combine(fullRoot, "src"));

        string tier = isOfficialSdk ? CommunityPortTierIds.OfficialSdk : CommunityPortTierIds.BareRecomp;
        string engine = isHolyland
            ? "Holyland Mod SDK"
            : isN64RecompPort
                ? "N64Recomp Mod SDK (.nrm)"
                : isShipPort
                    ? "Harkinian (.otr/.o2r)"
                    : isOfficialSdk
                        ? "Official Mod SDK"
                        : isBareXboxRecomp
                            ? "XboxRecomp"
                            : isBarePs2Recomp
                                ? "PS2Recomp"
                                : (hasSourceLayout ? "Recomp Source" : "Community Port");

        string platform = InferPlatform(combinedCorpus, isHolyland, isN64RecompPort, isBareXboxRecomp, isBarePs2Recomp);
        string? exeRel = ModWorkspaceService.TryFindRecommendedExeRelative(fullRoot, dirName);
        string? sourceRepoPath = hasSourceLayout ? fullRoot : null;

        if (isOfficialSdk)
        {
            notes.Add($"Detected {engine}");
        }
        else
        {
            notes.Add($"Detected {engine} (bare-bones / no formal mod SDK detected)");
        }
        if (!string.IsNullOrWhiteSpace(modLoadDir)) notes.Add($"Mods dir '{modLoadDir}/'");
        if (!string.IsNullOrWhiteSpace(exeRel)) notes.Add($"Exe '{exeRel}'");
        if (!string.IsNullOrWhiteSpace(upstreamUrl)) notes.Add(upstreamUrl);

        (string? matchedPath, string? matchedLabel) = MatchDecompOrReference(dirName, combinedCorpus, references, decomps);
        if (!string.IsNullOrWhiteSpace(matchedLabel))
        {
            notes.Add($"Matched SDK/Ref '{matchedLabel}'");
        }

        ModSdkContract? defaultContract = isOfficialSdk
            ? BuildStarterContract(dirName, upstreamUrl, modLoadDir ?? "mods", isHolyland, isN64RecompPort, fullRoot)
            : null;

        return new CommunityPortInspection
        {
            RootPath = fullRoot,
            SuggestedTitle = dirName,
            SuggestedPlatform = platform,
            SuggestedTier = tier,
            DetectedEngine = engine,
            DetectedUpstreamUrl = upstreamUrl,
            DetectedExeRelative = exeRel,
            DetectedModLoadDir = modLoadDir,
            DetectedSourceRepoPath = sourceRepoPath,
            MatchedDecompPath = matchedPath,
            MatchedDecompLabel = matchedLabel,
            DefaultContract = defaultContract,
            Notes = notes
        };
    }

    public static string GetContractPath(ModProjectEntry project)
        => Path.Combine(project.WorkshopPath, ContractFileName);

    public static ModSdkContract? LoadModContract(ModProjectEntry project)
    {
        string path = GetContractPath(project);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<ModSdkContract>(File.ReadAllText(path, Encoding.UTF8));
        }
        catch
        {
            return null;
        }
    }

    public static void SaveModContract(ModProjectEntry project, ModSdkContract contract)
    {
        if (string.IsNullOrWhiteSpace(project.WorkshopPath)) return;
        Directory.CreateDirectory(project.WorkshopPath);
        contract.SchemaVersion = 1;
        string path = GetContractPath(project);
        string tmp = path + $".{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(contract, JsonOptions), Encoding.UTF8);
        File.Move(tmp, path, overwrite: true);
    }

    public static ModSdkContract CreateDefaultContractForMod(
        string modTitle,
        string? portName = null,
        string? upstreamUrl = null,
        string? modLoadDir = null)
    {
        string slug = PublishSanitizerService.GetGameSlug(modTitle);
        string rootPrefix = string.IsNullOrWhiteSpace(modLoadDir) ? "mods" : modLoadDir.Trim().Trim('/', '\\');
        bool isHolyland = (portName ?? "").Contains("holyland", StringComparison.OrdinalIgnoreCase)
            || (upstreamUrl ?? "").Contains("holyland", StringComparison.OrdinalIgnoreCase);

        return new ModSdkContract
        {
            SchemaVersion = 1,
            PortName = string.IsNullOrWhiteSpace(portName) ? modTitle : portName.Trim(),
            UpstreamUrl = upstreamUrl,
            ModId = slug,
            ModRootInGame = $"{rootPrefix}/{slug}",
            PackageFormat = isHolyland ? "custom_ext" : "zip",
            PackageExtension = isHolyland ? ".hlmod" : ".zip",
            IncludeModRootFolder = true,
            RequiredFiles = ["manifest.json"],
            AllowedExtensions = [],
            SdkDocsPaths = [],
            Notes = isHolyland
                ? "Holyland Official Mod SDK format — run 'Appraise Port SDK' if v0.4.0+ uses custom manifest fields or hooks."
                : "Generated starter contract — run 'Appraise Port SDK' so Golem verifies exact manifest fields, folder paths, and archive format against this port's docs."
        };
    }

    public static string ResolveEffectiveModRoot(ModProjectEntry project, ModSdkContract contract)
    {
        string slug = string.IsNullOrWhiteSpace(contract.ModId)
            ? PublishSanitizerService.GetGameSlug(project.Title)
            : contract.ModId.Trim();
        string raw = (contract.ModRootInGame ?? "").Trim().Trim('/', '\\').Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(raw))
        {
            raw = $"mods/{slug}";
        }
        return raw.Replace("{mod_id}", slug, StringComparison.OrdinalIgnoreCase);
    }

    public static void EnsureSdkWorkspaceFiles(ModProjectEntry project, ModSdkContract? initialContract = null)
    {
        ModSdkContract contract = initialContract ?? LoadModContract(project) ?? CreateDefaultContractForMod(
            project.Title,
            project.SourceProjectTitle ?? project.Title,
            project.UpstreamPortUrl);
        if (string.IsNullOrWhiteSpace(contract.ModId))
        {
            contract.ModId = PublishSanitizerService.GetGameSlug(project.Title);
        }
        SaveModContract(project, contract);

        if (!string.IsNullOrWhiteSpace(project.ModdedPath) && Directory.Exists(project.ModdedPath))
        {
            string modRoot = ResolveEffectiveModRoot(project, contract);
            string modDir = Path.Combine(project.ModdedPath, modRoot.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(modDir);
        }
    }

    public static void EnsureTargetedRePlanDoc(ModProjectEntry project)
    {
        if (string.IsNullOrWhiteSpace(project.WorkshopPath)) return;
        string docsDir = Path.Combine(project.WorkshopPath, "docs");
        Directory.CreateDirectory(docsDir);
        string planPath = Path.Combine(docsDir, "TARGETED_RE_PLAN.md");
        if (File.Exists(planPath)) return;

        string approachLabel = string.Equals(project.ModApproach, ModApproachIds.BinaryOverride, StringComparison.OrdinalIgnoreCase)
            ? "Binary / Proxy Override (MinHook + loose asset overrides)"
            : "Source Fork + Targeted RE (recomp source edits / rebuild)";
        string portSrcLine = string.IsNullOrWhiteSpace(project.PortSourcePath)
            ? "(not linked yet — link local recomp source or binary folder in Connect Mod / workspace)"
            : project.PortSourcePath;
        string sdkLine = string.IsNullOrWhiteSpace(project.ReferenceSdkPath ?? project.DecompPath)
            ? "(none attached — can still lift targeted functions directly on demand)"
            : (project.ReferenceSdkPath ?? project.DecompPath)!;

        string md = $"""
            # Targeted RE & Mod Plan — {project.Title}

            - **Approach:** {approachLabel}
            - **Upstream Port:** {project.UpstreamPortUrl ?? "(unspecified)"}
            - **Port Source Repo:** `{portSrcLine}`
            - **Attached Decomp / Reference SDK (`READ-ONLY`):** `{sdkLine}`

            ## Strategy (Minimum Necessary RE)
            1. Do **not** decompile the whole game unless the mod needs core subsystems refactored.
            2. Locate only the target feature's callers, constants, structs, or hook points (`Modded/` or `PortSource`).
            3. Keep build scripts, proxy C++ sources, and patch generators inside `workshop/src/` and `workshop/tools/`.
            4. Copy only final runtime binaries/overrides cleanly into `Modded/` and register user settings in `workshop/tunables.json`.
            """;

        File.WriteAllText(planPath, md.TrimEnd() + "\n", Encoding.UTF8);
    }

    public static ModContractValidationResult ValidateModContract(
        ModProjectEntry project,
        ModSdkContract contract,
        ModDiffSummary diff)
    {
        var result = new ModContractValidationResult();
        string effectiveRoot = ResolveEffectiveModRoot(project, contract);
        string prefix = effectiveRoot.TrimEnd('/') + "/";

        foreach (ModFileDiffEntry change in diff.Changes)
        {
            if (change.Kind == ModFileChangeKind.Deleted) continue;
            string norm = ModWorkspaceService.NormalizeRelPath(change.RelativePath);
            if (ModWorkspaceService.IsPreservedPath(norm, project.PreservePaths)) continue;

            if (norm.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                || string.Equals(norm, effectiveRoot, StringComparison.OrdinalIgnoreCase))
            {
                result.MatchedFiles.Add(norm);

                if (contract.AllowedExtensions.Count > 0)
                {
                    string ext = Path.GetExtension(norm);
                    bool allowed = contract.AllowedExtensions.Any(e =>
                        string.Equals(EnsureLeadingDot(e), ext, StringComparison.OrdinalIgnoreCase));
                    if (!allowed && !string.IsNullOrWhiteSpace(ext))
                    {
                        result.Warnings.Add($"Extension '{ext}' on '{norm}' is not in AllowedExtensions.");
                    }
                }
            }
            else
            {
                result.OutOfScopeFiles.Add(norm);
            }
        }

        if (result.OutOfScopeFiles.Count > 0)
        {
            result.Errors.Add(
                $"{result.OutOfScopeFiles.Count} modified file(s) sit outside '{effectiveRoot}/' (e.g. '{result.OutOfScopeFiles[0]}'). Revert core port edits or update mod_contract.json.");
        }

        if (Directory.Exists(project.ModdedPath))
        {
            string modRootDisk = Path.Combine(project.ModdedPath, effectiveRoot.Replace('/', Path.DirectorySeparatorChar));
            foreach (string req in contract.RequiredFiles.Where(r => !string.IsNullOrWhiteSpace(r)))
            {
                string reqNorm = req.Trim().Replace('/', Path.DirectorySeparatorChar);
                string reqFull = Path.Combine(modRootDisk, reqNorm);
                if (!File.Exists(reqFull) && !Directory.Exists(reqFull))
                {
                    result.MissingRequiredFiles.Add(req);
                }
            }
        }

        if (result.MissingRequiredFiles.Count > 0)
        {
            result.Errors.Add($"Missing required SDK file(s) under '{effectiveRoot}/': {string.Join(", ", result.MissingRequiredFiles)}.");
        }

        if (result.MatchedFiles.Count == 0 && result.Errors.Count == 0)
        {
            result.Warnings.Add($"No files detected inside '{effectiveRoot}/' yet.");
        }

        result.IsValid = result.Errors.Count == 0;
        return result;
    }

    public static (int FileCount, long PackageBytes, string OutputPath, ModContractValidationResult Validation) ExportContractModPackage(
        ModProjectEntry project,
        ModSdkContract contract,
        string outputPath)
    {
        ModDiffSummary diff = ModWorkspaceService.ComputeLiveDiff(project);
        ModContractValidationResult validation = ValidateModContract(project, contract, diff);
        if (!validation.IsValid)
        {
            throw new InvalidOperationException("Contract validation failed:\n• " + string.Join("\n• ", validation.Errors));
        }

        string effectiveRoot = ResolveEffectiveModRoot(project, contract);
        string prefix = effectiveRoot.TrimEnd('/') + "/";
        string ext = string.IsNullOrWhiteSpace(contract.PackageExtension) ? ".zip" : EnsureLeadingDot(contract.PackageExtension);
        string fullOut = Path.GetFullPath(outputPath);
        if (!fullOut.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
        {
            fullOut = Path.ChangeExtension(fullOut, ext);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(fullOut)!);
        string tmpPkg = fullOut + $".{Guid.NewGuid():N}.tmp";

        int count = 0;
        bool wroteReadme = false;
        using (ZipArchive zip = ZipFile.Open(tmpPkg, ZipArchiveMode.Create))
        {
            foreach (string relPath in validation.MatchedFiles)
            {
                string src = Path.GetFullPath(Path.Combine(project.ModdedPath, relPath.Replace('/', Path.DirectorySeparatorChar)));
                if (!File.Exists(src)) continue;

                string entryName = contract.IncludeModRootFolder
                    ? relPath
                    : (relPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        ? relPath[prefix.Length..]
                        : relPath);
                if (string.IsNullOrWhiteSpace(entryName)) continue;

                if (string.Equals(Path.GetFileName(entryName), "README.md", StringComparison.OrdinalIgnoreCase))
                {
                    wroteReadme = true;
                }

                zip.CreateEntryFromFile(src, entryName, CompressionLevel.Optimal);
                count++;
            }

            if (!wroteReadme)
            {
                string readme = Path.Combine(project.WorkshopPath, "docs", "README.md");
                if (File.Exists(readme))
                {
                    string readmeEntry = contract.IncludeModRootFolder ? $"{effectiveRoot}/README.md" : "README.md";
                    zip.CreateEntryFromFile(readme, readmeEntry, CompressionLevel.Optimal);
                }
            }
        }

        File.Move(tmpPkg, fullOut, overwrite: true);
        return (count, new FileInfo(fullOut).Length, fullOut, validation);
    }

    public static void RunSelfTest()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"golem_cport_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            // 1. Inspect Official Mod SDK port (synthetic Holyland)
            string holylandDir = Path.Combine(tempRoot, "Holyland_v0.4.0");
            Directory.CreateDirectory(Path.Combine(holylandDir, "mods"));
            Directory.CreateDirectory(Path.Combine(holylandDir, "modding"));
            File.WriteAllText(Path.Combine(holylandDir, "holyland.exe"), "MZ");
            File.WriteAllText(Path.Combine(holylandDir, "README.md"),
                "# Holyland\nOfficial mod support via `.hlmod` packages and `manifest.json` under `https://github.com/Voicedrew11/holyland`.");

            var mockRef = new List<ReferenceLibraryEntry>
            {
                new() { Title = "King's Field IV", Platform = PlatformIds.Ps2, Category = "decomp", Path = Path.Combine(tempRoot, "ref_kf4") }
            };
            CommunityPortInspection holyInsp = InspectPortFolder(holylandDir, mockRef, null);
            if (holyInsp.SuggestedTier != CommunityPortTierIds.OfficialSdk
                || !string.Equals(holyInsp.DetectedUpstreamUrl, "https://github.com/Voicedrew11/holyland", StringComparison.OrdinalIgnoreCase)
                || holyInsp.DefaultContract is null
                || !string.Equals(holyInsp.DefaultContract.PackageExtension, ".hlmod", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(holyInsp.MatchedDecompLabel, "King's Field IV", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"CommunityPortService Holyland inspection failed: tier={holyInsp.SuggestedTier}, ext={holyInsp.DefaultContract?.PackageExtension}, ref={holyInsp.MatchedDecompLabel}.");
            }

            // 2. Inspect Bare-Bones Recomp (synthetic Mercenaries-Recompiled)
            string mercDir = Path.Combine(tempRoot, "Mercenaries-Recompiled");
            Directory.CreateDirectory(Path.Combine(mercDir, "src"));
            File.WriteAllText(Path.Combine(mercDir, "Build-From-Iso.ps1"), "# build\n");
            File.WriteAllText(Path.Combine(mercDir, "README.md"),
                "# Mercenaries-Recompiled\nXbox port via xboxrecomp: https://github.com/KraftMacAndChee/Mercenaries-Recompiled");

            CommunityPortInspection mercInsp = InspectPortFolder(mercDir, null, null);
            if (mercInsp.SuggestedTier != CommunityPortTierIds.BareRecomp
                || !string.Equals(mercInsp.SuggestedPlatform, "xbox", StringComparison.OrdinalIgnoreCase)
                || mercInsp.DefaultContract is not null)
            {
                throw new InvalidOperationException($"CommunityPortService Mercenaries inspection failed: tier={mercInsp.SuggestedTier}, plat={mercInsp.SuggestedPlatform}.");
            }

            // 3. Mod contract save, validation (fail + pass), and .hlmod export
            string vanillaDir = Path.Combine(tempRoot, "ModVanilla");
            string modRoot = Path.Combine(tempRoot, "ModWork");
            string moddedDir = Path.Combine(modRoot, "Modded");
            string workshopDir = Path.Combine(modRoot, "workshop");
            Directory.CreateDirectory(vanillaDir);
            Directory.CreateDirectory(moddedDir);
            Directory.CreateDirectory(workshopDir);
            File.WriteAllText(Path.Combine(vanillaDir, "holyland.exe"), "MZ");
            File.WriteAllText(Path.Combine(moddedDir, "holyland.exe"), "MZ");

            var modEntry = new ModProjectEntry
            {
                Id = "test_hlmod",
                Title = "Stamina Rebalance",
                Origin = ModOriginIds.CommunitySdkMod,
                ModApproach = ModApproachIds.SdkNative,
                WorkspaceRoot = modRoot,
                VanillaPath = vanillaDir,
                ModdedPath = moddedDir,
                WorkshopPath = workshopDir
            };

            ModSdkContract contract = CreateDefaultContractForMod("Stamina Rebalance", "Holyland", "https://github.com/Voicedrew11/holyland");
            EnsureSdkWorkspaceFiles(modEntry, contract);
            ModSdkContract? reloaded = LoadModContract(modEntry);
            if (reloaded is null || !string.Equals(reloaded.PackageExtension, ".hlmod", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("ModSdkContract round-trip failed.");
            }

            // Dirty core file + missing manifest -> validation must fail
            File.WriteAllText(Path.Combine(moddedDir, "extra_hack.dll"), "dirty");
            ModDiffSummary dirtyDiff = ModWorkspaceService.ComputeLiveDiff(modEntry);
            ModContractValidationResult invalidRes = ValidateModContract(modEntry, reloaded, dirtyDiff);
            if (invalidRes.IsValid || invalidRes.OutOfScopeFiles.Count == 0 || invalidRes.MissingRequiredFiles.Count == 0)
            {
                throw new InvalidOperationException("ValidateModContract should reject out-of-scope file and missing manifest.json.");
            }

            // Clean up dirty file & stage proper manifest + asset -> validation + .hlmod export must pass
            File.Delete(Path.Combine(moddedDir, "extra_hack.dll"));
            string sdkDir = Path.Combine(moddedDir, "mods", contract.ModId);
            Directory.CreateDirectory(sdkDir);
            File.WriteAllText(Path.Combine(sdkDir, "manifest.json"), "{ \"name\": \"Stamina Rebalance\" }");
            File.WriteAllText(Path.Combine(sdkDir, "patch.lua"), "return {}");

            string pkgOut = Path.Combine(tempRoot, "out", "stamina_rebalance.hlmod");
            var (exportedCount, pkgBytes, actualOut, cleanVal) = ExportContractModPackage(modEntry, reloaded, pkgOut);
            if (!cleanVal.IsValid || exportedCount != 2 || pkgBytes <= 0 || !File.Exists(actualOut))
            {
                throw new InvalidOperationException($"ExportContractModPackage failed: valid={cleanVal.IsValid}, count={exportedCount}.");
            }
            using (ZipArchive arc = ZipFile.OpenRead(actualOut))
            {
                if (!arc.Entries.Any(e => e.FullName.EndsWith("manifest.json", StringComparison.OrdinalIgnoreCase))
                    || arc.Entries.Any(e => e.FullName.EndsWith("holyland.exe", StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidOperationException("Exported .hlmod archive contents did not strictly match contract files.");
                }
            }

            Console.WriteLine("[self-test] CommunityPortService (Holyland Official SDK, Mercenaries Bare Recomp, mod_contract.json validate & .hlmod export) (OK)");
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static ModSdkContract BuildStarterContract(
        string portName,
        string? upstreamUrl,
        string modLoadDir,
        bool isHolyland,
        bool isN64Recomp,
        string rootDir)
    {
        var docs = new List<string>();
        foreach (string rel in new[] { "README.md", "docs/MODDING.md", "modding/README.md" })
        {
            if (File.Exists(Path.Combine(rootDir, rel.Replace('/', Path.DirectorySeparatorChar))))
            {
                docs.Add(rel);
            }
        }

        return new ModSdkContract
        {
            SchemaVersion = 1,
            PortName = portName,
            UpstreamUrl = upstreamUrl,
            ModId = "{mod_id}",
            ModRootInGame = $"{modLoadDir.Trim().Trim('/', '\\')}/{{mod_id}}",
            PackageFormat = (isHolyland || isN64Recomp) ? "custom_ext" : "zip",
            PackageExtension = isHolyland ? ".hlmod" : (isN64Recomp ? ".nrm" : ".zip"),
            IncludeModRootFolder = true,
            RequiredFiles = [isN64Recomp ? "mod.toml" : "manifest.json"],
            AllowedExtensions = [],
            SdkDocsPaths = docs,
            Notes = "Starter contract from port inspection — run 'Appraise Port SDK' inside the mod workspace to lock in the port's exact schema and hooks."
        };
    }

    private static string? TryDetectUpstreamUrl(string rootDir)
    {
        string gitConfig = Path.Combine(rootDir, ".git", "config");
        if (File.Exists(gitConfig))
        {
            string cfgText = ReadCappedFileText(gitConfig, 16384);
            Match m = GitHubUrlRegex.Match(cfgText);
            if (m.Success) return TrimGitSuffix(m.Value);
        }

        string readme = Path.Combine(rootDir, "README.md");
        if (File.Exists(readme))
        {
            string rdText = ReadCappedFileText(readme, 65536);
            Match m = GitHubUrlRegex.Match(rdText);
            if (m.Success) return TrimGitSuffix(m.Value);
        }
        return null;
    }

    private static string TrimGitSuffix(string url)
    {
        string u = url.Trim().TrimEnd('/', '.');
        if (u.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) u = u[..^4];
        return u;
    }

    private static string InferPlatform(string corpus, bool isHolyland, bool isN64Recomp, bool isXboxRecomp, bool isPs2Recomp)
    {
        if (isXboxRecomp || corpus.Contains("xboxrecomp", StringComparison.Ordinal)) return "xbox";
        if (isHolyland || isPs2Recomp || corpus.Contains("ps2", StringComparison.Ordinal) || corpus.Contains("king's field iv", StringComparison.Ordinal)) return PlatformIds.Ps2;
        if (isN64Recomp || corpus.Contains("n64", StringComparison.Ordinal)) return PlatformIds.N64;
        if (corpus.Contains("ps1", StringComparison.Ordinal) || corpus.Contains("psx", StringComparison.Ordinal) || corpus.Contains("psycross", StringComparison.Ordinal)) return PlatformIds.Ps1;
        return PlatformIds.Pc;
    }

    private static (string? Path, string? Label) MatchDecompOrReference(
        string dirName,
        string corpus,
        IReadOnlyList<ReferenceLibraryEntry>? references,
        IReadOnlyList<ResolvedProjectRecord>? decomps)
    {
        var terms = new List<string> { dirName };
        foreach (var kv in KnownPortAliases)
        {
            if (corpus.Contains(kv.Key, StringComparison.OrdinalIgnoreCase))
            {
                terms.AddRange(kv.Value);
            }
        }

        static string Norm(string s) => new string(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        List<string> normTerms = terms.Select(Norm).Where(t => t.Length >= 3).ToList();

        if (decomps is not null)
        {
            foreach (ResolvedProjectRecord r in decomps)
            {
                string rt = Norm(r.Snapshot.Title);
                if (rt.Length >= 3 && normTerms.Any(nt => rt.Contains(nt, StringComparison.Ordinal) || nt.Contains(rt, StringComparison.Ordinal)))
                {
                    string path = !string.IsNullOrWhiteSpace(r.Snapshot.DecompDir)
                        ? r.Snapshot.DecompDir
                        : (r.Snapshot.SemanticDir ?? "");
                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        return (path, $"{r.Snapshot.Title} (Golem Decomp)");
                    }
                }
            }
        }

        if (references is not null)
        {
            foreach (ReferenceLibraryEntry refEntry in references)
            {
                string rt = Norm(refEntry.Title);
                if (rt.Length >= 3 && normTerms.Any(nt => rt.Contains(nt, StringComparison.Ordinal) || nt.Contains(rt, StringComparison.Ordinal)))
                {
                    return (refEntry.Path, refEntry.Title);
                }
            }
        }

        return (null, null);
    }

    private static string? FindExistingDirName(List<string> topDirs, string[] candidates)
    {
        foreach (string c in candidates)
        {
            string? found = topDirs.FirstOrDefault(d => string.Equals(d, c, StringComparison.OrdinalIgnoreCase));
            if (found is not null) return found;
        }
        return null;
    }

    private static string ReadCappedFileText(string path, int maxBytes)
    {
        if (!File.Exists(path)) return "";
        try
        {
            using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int toRead = (int)Math.Min(maxBytes, fs.Length);
            byte[] buf = new byte[toRead];
            int n = fs.Read(buf, 0, toRead);
            return Encoding.UTF8.GetString(buf, 0, n);
        }
        catch
        {
            return "";
        }
    }

    private static string EnsureLeadingDot(string ext)
        => string.IsNullOrWhiteSpace(ext) ? "" : (ext.StartsWith('.') ? ext.Trim() : "." + ext.Trim());
}
