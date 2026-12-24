using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DecompObserver.Models;

namespace DecompObserver.Services;

public sealed class PcBinaryCandidate
{
    public string RelativePath { get; set; } = "";
    public string FullPath { get; set; } = "";
    public string FileName { get; set; } = "";
    public long SizeBytes { get; set; }
    public bool IsExe { get; set; }
    public string Architecture { get; set; } = "Unknown";
    public bool SelectedByDefault { get; set; }
    public int Score { get; set; }

    public string DisplayLabel =>
        $"{RelativePath} ({Architecture}, {ToolchainManagerService.FormatBytes(SizeBytes)})";
}

public sealed class PcGameScanResult
{
    public string InstallDir { get; set; } = "";
    public string SuggestedTitle { get; set; } = "";
    public List<PcBinaryCandidate> CandidateExes { get; set; } = [];
    public PcBinaryCandidate? RecommendedExe { get; set; }
    public List<PcBinaryCandidate> EngineDlls { get; set; } = [];
    public long TotalDefaultBytes { get; set; }
}

public sealed class PcIntakeBinaryRecord
{
    [JsonPropertyName("relative_path")]
    public string RelativePath { get; set; } = "";

    [JsonPropertyName("size_bytes")]
    public long SizeBytes { get; set; }

    [JsonPropertyName("architecture")]
    public string Architecture { get; set; } = "Unknown";

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = "";
}

public sealed class PcIntakeManifest
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("game_title")]
    public string GameTitle { get; set; } = "";

    [JsonPropertyName("install_dir")]
    public string InstallDir { get; set; } = "";

    [JsonPropertyName("main_exe_relative")]
    public string MainExeRelative { get; set; } = "";

    [JsonPropertyName("launch_exe_relative")]
    public string? LaunchExeRelative { get; set; }

    [JsonPropertyName("launch_args")]
    public string? LaunchArgs { get; set; }

    [JsonPropertyName("snapshotted_at_utc")]
    public string SnapshottedAtUtc { get; set; } = "";

    [JsonPropertyName("estimated_code_bytes")]
    public long? EstimatedCodeBytes { get; set; }

    [JsonPropertyName("estimated_code_source")]
    public string? EstimatedCodeSource { get; set; }

    [JsonPropertyName("estimated_sdk_bytes")]
    public long? EstimatedSdkBytes { get; set; }

    [JsonPropertyName("estimated_function_count")]
    public int? EstimatedFunctionCount { get; set; }

    [JsonPropertyName("detected_middleware")]
    public List<string>? DetectedMiddleware { get; set; }

    [JsonPropertyName("binaries")]
    public List<PcIntakeBinaryRecord> Binaries { get; set; } = [];
}

public sealed class PcBackedUpFileEntry
{
    [JsonPropertyName("relative_path")]
    public string RelativePath { get; set; } = "";

    [JsonPropertyName("backup_relative_path")]
    public string BackupRelativePath { get; set; } = "";

    [JsonPropertyName("original_sha256")]
    public string OriginalSha256 { get; set; } = "";
}

public sealed class PcDeployManifest
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("game_title")]
    public string GameTitle { get; set; } = "";

    [JsonPropertyName("deployed_at_utc")]
    public string DeployedAtUtc { get; set; } = "";

    [JsonPropertyName("golem_port_dir")]
    public string GolemPortDir { get; set; } = "";

    [JsonPropertyName("source_stage_dir")]
    public string SourceStageDir { get; set; } = "";

    [JsonPropertyName("deployed_files")]
    public List<string> DeployedFiles { get; set; } = [];

    [JsonPropertyName("backed_up_files")]
    public List<PcBackedUpFileEntry> BackedUpFiles { get; set; } = [];

    [JsonPropertyName("created_dirs")]
    public List<string> CreatedDirs { get; set; } = [];
}

public sealed class PcDeployStatus
{
    public bool InstallDirExists { get; set; }
    public bool IsDeployed { get; set; }
    public string? DeployedAtUtc { get; set; }
    public int DeployedFileCount { get; set; }
    public int BackedUpFileCount { get; set; }
    public string? StageDir { get; set; }
    public int StageFileCount { get; set; }
    public long StageTotalBytes { get; set; }
    public string? ManifestPath { get; set; }
}

public sealed class PcDeployResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public int DeployedCount { get; set; }
    public int BackedUpCount { get; set; }
    public int RestoredCount { get; set; }
    public string? OutputPath { get; set; }
}

/// <summary>
/// Deterministic PC game binary intake, clean deploy-to-game-folder, vanilla restore, and release export.
/// </summary>
public static class PcGameDeployService
{
    public const string ManifestFileName = ".golem_manifest.json";
    public const string BackupFolderName = "_golem_vanilla_backup";
    public const string IntakeManifestFileName = "intake_manifest.json";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static readonly HashSet<string> SkipScanSubdirs = new(StringComparer.OrdinalIgnoreCase)
    {
        BackupFolderName, "_CommonRedist", "redist", "DirectX", "DotNet", "Support", "__Installer", ".git"
    };

    private static readonly string[] UtilityExeHints =
    [
        "unins", "setup", "redist", "vcredist", "dxsetup", "crash", "updater", "config", "launcher", "benchmark",
        "patcher", "installer"
    ];

    public static bool IsUtilityExeName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return true;
        string lower = Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant();
        return UtilityExeHints.Any(h => lower.Contains(h, StringComparison.Ordinal));
    }

    private static readonly string[] PreferredExeDirs =
    [
        "bin32", "bin64", "bin", "system", "game", "win32", "win64"
    ];

    private static readonly string[] RedistDllPrefixes =
    [
        "msvcr", "msvcp", "vcruntime", "d3dx9_", "d3dx10_", "d3dx11_", "d3dcompiler",
        "xinput", "xaudio", "api-ms-", "ucrtbase", "concrt", "mfc", "vcomp", "nvapi", "amd_"
    ];

    private static readonly HashSet<string> SkippedStageDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "CMakeFiles", "_deps", "obj", ".cmake", "Testing", ".git", "__pycache__"
    };

    private static readonly HashSet<string> SkippedStageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".obj", ".o", ".lib", ".a", ".exp", ".ilk", ".pdb", ".tlog", ".log",
        ".ninja_deps", ".ninja_log", ".lastbuildstate"
    };

    private static readonly HashSet<string> SkippedStageFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CMakeCache.txt", "build.ninja", "cmake_install.cmake", "CTestTestfile.cmake"
    };

    private const long MaxDefaultDllBytes = 64L * 1024L * 1024L;

    /// <summary>
    /// Reads the COFF machine field of a Windows PE binary without modifying the file.
    /// </summary>
    public static string ReadPeArchitecture(string filePath)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var br = new BinaryReader(fs);
            if (fs.Length < 0x40 || br.ReadUInt16() != 0x5A4D) // MZ
            {
                return "Unknown";
            }
            fs.Seek(0x3C, SeekOrigin.Begin);
            uint peOffset = br.ReadUInt32();
            if (peOffset > fs.Length - 6)
            {
                return "Unknown";
            }
            fs.Seek(peOffset, SeekOrigin.Begin);
            if (br.ReadUInt32() != 0x00004550) // PE\0\0
            {
                return "Unknown";
            }
            ushort machine = br.ReadUInt16();
            return machine switch
            {
                0x014C => "x86",
                0x8664 => "x64",
                _ => "Unknown"
            };
        }
        catch
        {
            return "Unknown";
        }
    }

    /// <summary>
    /// Scans an installed PC game directory for candidate executables and sibling engine DLLs.
    /// </summary>
    public static PcGameScanResult ScanPcGameFolder(string folderPath, string? titleHint = null)
    {
        string fullRoot = Path.GetFullPath(folderPath.Trim().Trim('"'));
        if (!Directory.Exists(fullRoot))
        {
            throw new DirectoryNotFoundException($"PC game folder does not exist: {fullRoot}");
        }

        string dirName = Path.GetFileName(fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        string suggestedTitle = !string.IsNullOrWhiteSpace(titleHint)
            ? titleHint.Trim()
            : (string.IsNullOrWhiteSpace(dirName) ? "PC Game" : dirName);

        var exePaths = EnumerateExeCandidatesBounded(fullRoot, maxDepth: 2);
        var candidates = new List<PcBinaryCandidate>(exePaths.Count);
        foreach (string exePath in exePaths)
        {
            string rel = NormalizeRelPath(Path.GetRelativePath(fullRoot, exePath));
            string fileName = Path.GetFileName(exePath);
            long size = SafeLen(exePath);
            string arch = ReadPeArchitecture(exePath);
            int score = ScoreExeCandidate(rel, fileName, size, suggestedTitle, arch);
            candidates.Add(new PcBinaryCandidate
            {
                RelativePath = rel,
                FullPath = exePath,
                FileName = fileName,
                SizeBytes = size,
                IsExe = true,
                Architecture = arch,
                SelectedByDefault = false,
                Score = score
            });
        }

        candidates = candidates
            .OrderByDescending(c => c.Score)
            .ThenByDescending(c => c.SizeBytes)
            .ThenBy(c => c.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        PcBinaryCandidate? recommended = candidates.FirstOrDefault();
        if (recommended is not null)
        {
            recommended.SelectedByDefault = true;
        }

        List<PcBinaryCandidate> dlls = recommended is not null
            ? DiscoverSiblingDlls(fullRoot, recommended.RelativePath)
            : [];

        long totalDefault = (recommended?.SizeBytes ?? 0) + dlls.Where(d => d.SelectedByDefault).Sum(d => d.SizeBytes);

        return new PcGameScanResult
        {
            InstallDir = fullRoot,
            SuggestedTitle = suggestedTitle,
            CandidateExes = candidates,
            RecommendedExe = recommended,
            EngineDlls = dlls,
            TotalDefaultBytes = totalDefault
        };
    }

    /// <summary>
    /// Lists DLL files in the same directory as the chosen executable, pre-selecting likely game/engine DLLs.
    /// </summary>
    public static List<PcBinaryCandidate> DiscoverSiblingDlls(string installDir, string exeRelativePath)
    {
        string fullRoot = Path.GetFullPath(installDir);
        string exeFull = Path.GetFullPath(Path.Combine(fullRoot, exeRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        string? dir = Path.GetDirectoryName(exeFull);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            return [];
        }

        var result = new List<PcBinaryCandidate>();
        try
        {
            foreach (string dllPath in Directory.EnumerateFiles(dir, "*.dll", SearchOption.TopDirectoryOnly)
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                string fileName = Path.GetFileName(dllPath);
                string rel = NormalizeRelPath(Path.GetRelativePath(fullRoot, dllPath));
                long size = SafeLen(dllPath);
                string arch = ReadPeArchitecture(dllPath);
                bool isRedist = IsRedistDll(fileName);
                bool selectedByDefault = !isRedist && size <= MaxDefaultDllBytes;
                result.Add(new PcBinaryCandidate
                {
                    RelativePath = rel,
                    FullPath = dllPath,
                    FileName = fileName,
                    SizeBytes = size,
                    IsExe = false,
                    Architecture = arch,
                    SelectedByDefault = selectedByDefault,
                    Score = selectedByDefault ? 10 : 0
                });
            }
        }
        catch { }

        return result;
    }

    /// <summary>
    /// Snapshots selected PE binaries from the install folder into semantic/&lt;Game&gt;/intake/ without modifying the install folder.
    /// </summary>
    public static PcIntakeManifest SnapshotBinariesToIntake(
        string installDir,
        string semanticDir,
        string gameTitle,
        string mainExeRelativePath,
        IReadOnlyList<string> selectedRelativeBinaries)
    {
        string fullInstall = Path.GetFullPath(installDir);
        string intakeDir = Path.Combine(Path.GetFullPath(semanticDir), "intake");
        Directory.CreateDirectory(intakeDir);

        string normMain = NormalizeRelPath(mainExeRelativePath);
        var uniqueRel = new List<string> { normMain };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { normMain };
        foreach (string rel in selectedRelativeBinaries)
        {
            string norm = NormalizeRelPath(rel);
            if (!string.IsNullOrWhiteSpace(norm) && seen.Add(norm))
            {
                uniqueRel.Add(norm);
            }
        }

        var records = new List<PcIntakeBinaryRecord>(uniqueRel.Count);
        foreach (string rel in uniqueRel)
        {
            string src = ResolveSafeUnderRoot(fullInstall, rel);
            if (!File.Exists(src)) continue;

            string dst = ResolveSafeUnderRoot(intakeDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(src, dst, overwrite: true);

            records.Add(new PcIntakeBinaryRecord
            {
                RelativePath = rel,
                SizeBytes = SafeLen(dst),
                Architecture = ReadPeArchitecture(dst),
                Sha256 = ComputeSha256Hex(dst)
            });
        }

        CodeSizeEstimate? codeEst = BinaryCodeEstimatorService.EstimatePcBinaries(
            intakeDir,
            records.Select(r => r.RelativePath).ToList());

        var manifest = new PcIntakeManifest
        {
            SchemaVersion = 1,
            GameTitle = gameTitle.Trim(),
            InstallDir = fullInstall,
            MainExeRelative = normMain,
            SnapshottedAtUtc = DateTime.UtcNow.ToString("O"),
            EstimatedCodeBytes = codeEst?.EstimatedCodeBytes,
            EstimatedCodeSource = codeEst?.SourceLabel,
            EstimatedSdkBytes = codeEst?.EstimatedSdkBytes,
            EstimatedFunctionCount = codeEst?.EstimatedFunctionCount,
            DetectedMiddleware = codeEst?.DetectedMiddleware is { Count: > 0 } ? codeEst.DetectedMiddleware.ToList() : null,
            Binaries = records
        };

        string manifestPath = Path.Combine(intakeDir, IntakeManifestFileName);
        WriteJsonAtomic(manifestPath, manifest);
        return manifest;
    }

    public static PcIntakeManifest? TryReadIntakeManifest(string semanticDir)
    {
        string path = Path.Combine(semanticDir, "intake", IntakeManifestFileName);
        if (!File.Exists(path)) return null;
        try
        {
            PcIntakeManifest? manifest = JsonSerializer.Deserialize<PcIntakeManifest>(File.ReadAllText(path));
            if (manifest is not null && !string.IsNullOrWhiteSpace(manifest.InstallDir))
            {
                manifest.InstallDir = CrossOsPath.TranslateForCurrentOs(
                    manifest.InstallDir,
                    ToolchainManagerService.ResolveGolemRoot()) ?? manifest.InstallDir;
            }
            return manifest;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// If <paramref name="installDir"/> has been wrapped by Golem Mods into Vanilla/ + Modded/
    /// (via <c>.golem_mod.json</c> or matching Vanilla/Modded folders), returns the Vanilla directory;
    /// otherwise returns <paramref name="installDir"/>.
    /// </summary>
    public static string? ResolveEffectiveVanillaDir(string? installDir)
    {
        if (string.IsNullOrWhiteSpace(installDir) || !Directory.Exists(installDir))
        {
            return installDir;
        }

        try
        {
            string fullRoot = Path.GetFullPath(installDir.Trim().Trim('"'));
            GolemModManifest? modManifest = ModWorkspaceService.TryReadModManifest(fullRoot);
            if (modManifest is not null && !string.IsNullOrWhiteSpace(modManifest.VanillaPath))
            {
                string rawVanilla = modManifest.VanillaPath.Trim().Replace('/', Path.DirectorySeparatorChar);
                string resolvedVanilla = Path.IsPathRooted(rawVanilla)
                    ? Path.GetFullPath(rawVanilla)
                    : Path.GetFullPath(Path.Combine(fullRoot, rawVanilla));
                if (Directory.Exists(resolvedVanilla))
                {
                    return resolvedVanilla;
                }
            }

            string candidateVanilla = Path.Combine(fullRoot, "Vanilla");
            string candidateModded = Path.Combine(fullRoot, "Modded");
            if (Directory.Exists(candidateVanilla) && Directory.Exists(candidateModded))
            {
                return candidateVanilla;
            }

            return fullRoot;
        }
        catch
        {
            return installDir;
        }
    }

    public static string? ResolveLaunchExecutable(PcIntakeManifest? intake)
    {
        if (intake is null) return null;

        static string? TryResolveCandidate(string? installDir, string? exeRelOrPath)
        {
            if (string.IsNullOrWhiteSpace(exeRelOrPath)) return null;
            string normalized = exeRelOrPath.Trim().Replace('/', Path.DirectorySeparatorChar);
            string fullPath = Path.IsPathRooted(normalized)
                ? Path.GetFullPath(normalized)
                : (!string.IsNullOrWhiteSpace(installDir)
                    ? Path.GetFullPath(Path.Combine(installDir, normalized))
                    : "");
            return !string.IsNullOrWhiteSpace(fullPath) && File.Exists(fullPath) ? fullPath : null;
        }

        string? vanillaDir = ResolveEffectiveVanillaDir(intake.InstallDir);
        return TryResolveCandidate(vanillaDir, intake.LaunchExeRelative)
            ?? TryResolveCandidate(vanillaDir, intake.MainExeRelative)
            ?? TryResolveCandidate(intake.InstallDir, intake.LaunchExeRelative)
            ?? TryResolveCandidate(intake.InstallDir, intake.MainExeRelative);
    }

    public static bool SaveLaunchConfig(string semanticDir, string? launchExeRelative, string? launchArgs)
    {
        if (string.IsNullOrWhiteSpace(semanticDir)) return false;
        string manifestPath = Path.Combine(semanticDir, "intake", IntakeManifestFileName);
        PcIntakeManifest? manifest = TryReadIntakeManifest(semanticDir);
        if (manifest is null) return false;

        manifest.LaunchExeRelative = string.IsNullOrWhiteSpace(launchExeRelative)
            ? null
            : NormalizeRelPath(launchExeRelative.Trim());
        manifest.LaunchArgs = string.IsNullOrWhiteSpace(launchArgs)
            ? null
            : launchArgs.Trim();

        WriteJsonAtomic(manifestPath, manifest);
        return true;
    }

    /// <summary>
    /// Resolves clean deployable files from pc port/&lt;Game&gt;/deploy/ (preferred) or out/ (filtering build intermediates).
    /// </summary>
    public static (string? StageDir, List<(string RelativePath, string FullPath, long SizeBytes)> Files)
        ResolveDeployStageFiles(string? pcPortDir)
    {
        if (string.IsNullOrWhiteSpace(pcPortDir) || !Directory.Exists(pcPortDir))
        {
            return (null, []);
        }

        string deployDir = Path.Combine(pcPortDir, "deploy");
        if (Directory.Exists(deployDir))
        {
            List<(string RelativePath, string FullPath, long SizeBytes)> deployFiles = CollectStageFiles(deployDir, deployDir);
            if (deployFiles.Count > 0)
            {
                return (deployDir, deployFiles);
            }
        }

        string outDir = Path.Combine(pcPortDir, "out");
        if (!Directory.Exists(outDir))
        {
            return (null, []);
        }

        string effectiveStageDir = outDir;
        try
        {
            bool hasRootFiles = Directory.EnumerateFiles(outDir, "*", SearchOption.TopDirectoryOnly)
                .Any(f => !IsSkippedStageFile(Path.GetFileName(f)));
            if (!hasRootFiles)
            {
                List<string> subdirs = Directory.EnumerateDirectories(outDir, "*", SearchOption.TopDirectoryOnly)
                    .Where(d => !SkippedStageDirs.Contains(Path.GetFileName(d)))
                    .ToList();
                if (subdirs.Count == 1)
                {
                    effectiveStageDir = subdirs[0];
                }
            }
        }
        catch { }

        List<(string RelativePath, string FullPath, long SizeBytes)> outFiles = CollectStageFiles(effectiveStageDir, effectiveStageDir);
        return outFiles.Count > 0 ? (effectiveStageDir, outFiles) : (effectiveStageDir, []);
    }

    public static PcDeployStatus GetDeployStatus(string? installDir, string? pcPortDir)
    {
        (string? stageDir, var stageFiles) = ResolveDeployStageFiles(pcPortDir);
        bool dirExists = !string.IsNullOrWhiteSpace(installDir) && Directory.Exists(installDir);
        string? manifestPath = dirExists ? Path.Combine(installDir!, ManifestFileName) : null;
        PcDeployManifest? manifest = manifestPath is not null && File.Exists(manifestPath)
            ? TryReadDeployManifest(manifestPath)
            : null;

        return new PcDeployStatus
        {
            InstallDirExists = dirExists,
            IsDeployed = manifest is not null,
            DeployedAtUtc = manifest?.DeployedAtUtc,
            DeployedFileCount = manifest?.DeployedFiles.Count ?? 0,
            BackedUpFileCount = manifest?.BackedUpFiles.Count ?? 0,
            StageDir = stageDir,
            StageFileCount = stageFiles.Count,
            StageTotalBytes = stageFiles.Sum(f => f.SizeBytes),
            ManifestPath = manifestPath
        };
    }

    /// <summary>
    /// Deterministically deploys clean built mod/port artifacts into the PC game folder, backing up any overwritten vanilla files.
    /// </summary>
    public static PcDeployResult DeployToGameFolder(string gameTitle, string installDir, string pcPortDir)
    {
        if (string.IsNullOrWhiteSpace(installDir) || !Directory.Exists(installDir))
        {
            return new PcDeployResult { Success = false, Message = "PC game install folder was not found." };
        }

        string fullInstall = Path.GetFullPath(installDir);
        (string? stageDir, var stageFiles) = ResolveDeployStageFiles(pcPortDir);
        if (stageDir is null || stageFiles.Count == 0)
        {
            return new PcDeployResult
            {
                Success = false,
                Message = $"No deployable files found. Build into pc port/{SanitizeSlug(gameTitle)}/out/ or place files in deploy/ first."
            };
        }

        string manifestPath = Path.Combine(fullInstall, ManifestFileName);
        string backupRoot = Path.Combine(fullInstall, BackupFolderName);
        PcDeployManifest? existing = File.Exists(manifestPath) ? TryReadDeployManifest(manifestPath) : null;

        var backedUpMap = new Dictionary<string, PcBackedUpFileEntry>(StringComparer.OrdinalIgnoreCase);
        var createdDirsSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var previouslyDeployedOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (existing is not null)
        {
            foreach (PcBackedUpFileEntry b in existing.BackedUpFiles)
            {
                string key = NormalizeRelPath(b.RelativePath);
                backedUpMap[key] = b;
            }
            foreach (string d in existing.CreatedDirs)
            {
                createdDirsSet.Add(NormalizeRelPath(d));
            }
            foreach (string oldRel in existing.DeployedFiles)
            {
                string normOld = NormalizeRelPath(oldRel);
                if (!backedUpMap.ContainsKey(normOld))
                {
                    previouslyDeployedOnly.Add(normOld);
                }
            }
        }

        // Remove stale Golem-added files that are no longer in the new stage set (unless backed up, which we keep intact)
        var newRelSet = new HashSet<string>(stageFiles.Select(f => f.RelativePath), StringComparer.OrdinalIgnoreCase);
        foreach (string staleRel in previouslyDeployedOnly)
        {
            if (newRelSet.Contains(staleRel)) continue;
            try
            {
                string stalePath = ResolveSafeUnderRoot(fullInstall, staleRel);
                if (File.Exists(stalePath))
                {
                    File.Delete(stalePath);
                }
            }
            catch { }
        }

        int newBackupsCount = 0;
        var deployedList = new List<string>(stageFiles.Count);
        foreach ((string relPath, string srcFull, _) in stageFiles)
        {
            string targetPath = ResolveSafeUnderRoot(fullInstall, relPath);
            string targetDir = Path.GetDirectoryName(targetPath)!;
            TrackMissingAncestorDirs(fullInstall, targetDir, createdDirsSet);
            Directory.CreateDirectory(targetDir);

            // Never clobber an already-recorded vanilla backup on re-deploy
            if (File.Exists(targetPath)
                && !backedUpMap.ContainsKey(relPath)
                && !previouslyDeployedOnly.Contains(relPath))
            {
                string backupRel = NormalizeRelPath(Path.Combine(BackupFolderName, relPath.Replace('/', Path.DirectorySeparatorChar)));
                string backupPath = ResolveSafeUnderRoot(fullInstall, relPath, backupRoot);
                Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
                File.Copy(targetPath, backupPath, overwrite: true);

                backedUpMap[relPath] = new PcBackedUpFileEntry
                {
                    RelativePath = relPath,
                    BackupRelativePath = backupRel,
                    OriginalSha256 = ComputeSha256Hex(backupPath)
                };
                newBackupsCount++;
            }

            File.Copy(srcFull, targetPath, overwrite: true);
            deployedList.Add(relPath);
        }

        var updatedManifest = new PcDeployManifest
        {
            SchemaVersion = 1,
            GameTitle = gameTitle.Trim(),
            DeployedAtUtc = DateTime.UtcNow.ToString("O"),
            GolemPortDir = Path.GetFullPath(pcPortDir),
            SourceStageDir = stageDir,
            DeployedFiles = deployedList,
            BackedUpFiles = backedUpMap.Values.OrderBy(b => b.RelativePath, StringComparer.OrdinalIgnoreCase).ToList(),
            CreatedDirs = createdDirsSet.OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList()
        };

        WriteJsonAtomic(manifestPath, updatedManifest);

        string backupNote = updatedManifest.BackedUpFiles.Count > 0
            ? $" ({updatedManifest.BackedUpFiles.Count} vanilla file(s) safely backed up in {BackupFolderName}/)"
            : "";
        return new PcDeployResult
        {
            Success = true,
            Message = $"Deployed {deployedList.Count} file(s) to {fullInstall}{backupNote}.",
            DeployedCount = deployedList.Count,
            BackedUpCount = newBackupsCount,
            OutputPath = manifestPath
        };
    }

    /// <summary>
    /// Removes all Golem-deployed files tracked in .golem_manifest.json and restores any backed-up vanilla files.
    /// </summary>
    public static PcDeployResult RestoreVanilla(string installDir)
    {
        if (string.IsNullOrWhiteSpace(installDir) || !Directory.Exists(installDir))
        {
            return new PcDeployResult { Success = false, Message = "PC game install folder was not found." };
        }

        string fullInstall = Path.GetFullPath(installDir);
        string manifestPath = Path.Combine(fullInstall, ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            return new PcDeployResult { Success = false, Message = "Game folder is already vanilla (no .golem_manifest.json found)." };
        }

        PcDeployManifest? manifest = TryReadDeployManifest(manifestPath);
        if (manifest is null)
        {
            return new PcDeployResult { Success = false, Message = "Could not parse .golem_manifest.json." };
        }

        int removedCount = 0;
        foreach (string rel in manifest.DeployedFiles)
        {
            try
            {
                string target = ResolveSafeUnderRoot(fullInstall, rel);
                if (File.Exists(target))
                {
                    File.Delete(target);
                    removedCount++;
                }
            }
            catch { }
        }

        int restoredCount = 0;
        string backupRoot = Path.Combine(fullInstall, BackupFolderName);
        foreach (PcBackedUpFileEntry b in manifest.BackedUpFiles)
        {
            try
            {
                string backupPath = ResolveSafeUnderRoot(fullInstall, b.RelativePath, backupRoot);
                if (!File.Exists(backupPath)) continue;

                string restoreTarget = ResolveSafeUnderRoot(fullInstall, b.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(restoreTarget)!);
                File.Copy(backupPath, restoreTarget, overwrite: true);
                File.Delete(backupPath);
                restoredCount++;
            }
            catch { }
        }

        foreach (string dirRel in manifest.CreatedDirs
            .OrderByDescending(d => d.Length))
        {
            try
            {
                string dirFull = ResolveSafeUnderRoot(fullInstall, dirRel);
                if (Directory.Exists(dirFull) && !Directory.EnumerateFileSystemEntries(dirFull).Any())
                {
                    Directory.Delete(dirFull);
                }
            }
            catch { }
        }

        TryDeleteEmptyDirectoriesRecursive(backupRoot);
        if (File.Exists(manifestPath))
        {
            File.Delete(manifestPath);
        }

        return new PcDeployResult
        {
            Success = true,
            Message = $"Restored vanilla state: removed {removedCount} deployed file(s) and restored {restoredCount} backup(s).",
            DeployedCount = removedCount,
            RestoredCount = restoredCount
        };
    }

    /// <summary>
    /// Creates a clean distributable .zip release from pc port/&lt;Game&gt;/out/ or deploy/ with zero retail game assets.
    /// </summary>
    public static PcDeployResult ExportCleanReleaseZip(string gameTitle, string pcPortDir, string? explicitZipPath = null)
    {
        (string? stageDir, var stageFiles) = ResolveDeployStageFiles(pcPortDir);
        if (stageDir is null || stageFiles.Count == 0)
        {
            return new PcDeployResult
            {
                Success = false,
                Message = "No clean build files found in out/ or deploy/ to export."
            };
        }

        string releasesDir = Path.Combine(pcPortDir, "releases");
        Directory.CreateDirectory(releasesDir);

        string zipPath = !string.IsNullOrWhiteSpace(explicitZipPath)
            ? Path.GetFullPath(explicitZipPath)
            : Path.Combine(releasesDir, $"{SanitizeSlug(gameTitle)}_PCRelease_{DateTime.UtcNow:yyyyMMdd-HHmm}.zip");

        Directory.CreateDirectory(Path.GetDirectoryName(zipPath)!);
        if (File.Exists(zipPath)) File.Delete(zipPath);

        using (var fs = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            foreach ((string relPath, string fullPath, _) in stageFiles)
            {
                zip.CreateEntryFromFile(fullPath, relPath, CompressionLevel.Optimal);
            }

            ZipArchiveEntry readme = zip.CreateEntry("README_INSTALL.txt", CompressionLevel.Optimal);
            using var writer = new StreamWriter(readme.Open(), Encoding.UTF8);
            writer.WriteLine($"{gameTitle} — Clean Golem PC Mod / Port Release");
            writer.WriteLine(new string('=', 56));
            writer.WriteLine();
            writer.WriteLine("Contains ONLY user-authored/rebuilt mod and port binaries (zero retail game assets).");
            writer.WriteLine();
            writer.WriteLine("Manual Install:");
            writer.WriteLine("  1. Extract the contents of this archive directly into your installed game folder.");
            writer.WriteLine("  2. Or manage deployment / 1-click Restore Vanilla automatically inside Golem.");
            writer.WriteLine();
            writer.WriteLine("Included files:");
            foreach ((string relPath, _, _) in stageFiles)
            {
                writer.WriteLine($"  - {relPath}");
            }
        }

        return new PcDeployResult
        {
            Success = true,
            Message = $"Exported clean release archive ({stageFiles.Count} file(s)): {zipPath}",
            DeployedCount = stageFiles.Count,
            OutputPath = zipPath
        };
    }

    public static void RunSelfTest()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"golem_pc_deploy_selftest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            string gameDir = Path.Combine(tempRoot, "InstalledGame");
            string dataDir = Path.Combine(gameDir, "Data");
            Directory.CreateDirectory(dataDir);

            // Minimal valid MZ + PE32 (x86 0x014C) headers
            byte[] peHeader = new byte[0x100];
            peHeader[0] = (byte)'M';
            peHeader[1] = (byte)'Z';
            BitConverter.GetBytes(0x80u).CopyTo(peHeader, 0x3C);
            peHeader[0x80] = (byte)'P';
            peHeader[0x81] = (byte)'E';
            BitConverter.GetBytes((ushort)0x014C).CopyTo(peHeader, 0x84);

            byte[] vanillaEngine = new byte[peHeader.Length + 64];
            peHeader.CopyTo(vanillaEngine, 0);
            Encoding.ASCII.GetBytes("VANILLA_ENGINE_V1").CopyTo(vanillaEngine, peHeader.Length);

            File.WriteAllBytes(Path.Combine(gameDir, "TestGame.exe"), peHeader);
            File.WriteAllBytes(Path.Combine(gameDir, "Engine.dll"), vanillaEngine);
            File.WriteAllBytes(Path.Combine(gameDir, "msvcr100.dll"), peHeader);
            File.WriteAllBytes(Path.Combine(dataDir, "textures.pak"), new byte[] { 1, 2, 3, 4 });

            PcGameScanResult scan = ScanPcGameFolder(gameDir);
            if (scan.RecommendedExe?.RelativePath != "TestGame.exe" || scan.RecommendedExe.Architecture != "x86")
                throw new InvalidOperationException("PcGameDeployService self-test failed: main exe scan mismatch.");
            if (!scan.EngineDlls.Any(d => d.FileName == "Engine.dll" && d.SelectedByDefault))
                throw new InvalidOperationException("PcGameDeployService self-test failed: Engine.dll should be selected.");
            if (scan.EngineDlls.Any(d => d.FileName == "msvcr100.dll" && d.SelectedByDefault))
                throw new InvalidOperationException("PcGameDeployService self-test failed: msvcr100.dll should not be selected by default.");

            string semDir = Path.Combine(tempRoot, "semantic", "TestGame");
            string portDir = Path.Combine(tempRoot, "pc port", "TestGame");
            string outPresetDir = Path.Combine(portDir, "out", "windows-clang");
            Directory.CreateDirectory(outPresetDir);

            PcIntakeManifest intake = SnapshotBinariesToIntake(
                gameDir, semDir, "TestGame", "TestGame.exe", ["TestGame.exe", "Engine.dll"]);
            if (intake.Binaries.Count != 2 || !File.Exists(Path.Combine(semDir, "intake", IntakeManifestFileName)))
                throw new InvalidOperationException("PcGameDeployService self-test failed: intake snapshot incomplete.");
            if (File.Exists(Path.Combine(gameDir, ManifestFileName)))
                throw new InvalidOperationException("PcGameDeployService self-test failed: intake touched install dir.");

            // Stage mod DLL + replacement Engine.dll + skipped .pdb/.obj
            byte[] modEngineV1 = Encoding.ASCII.GetBytes("MOD_ENGINE_V1");
            byte[] modProxy = Encoding.ASCII.GetBytes("PROXY_DINPUT8");
            File.WriteAllBytes(Path.Combine(outPresetDir, "Engine.dll"), modEngineV1);
            File.WriteAllBytes(Path.Combine(outPresetDir, "dinput8.dll"), modProxy);
            File.WriteAllBytes(Path.Combine(outPresetDir, "Engine.pdb"), new byte[] { 9, 9 });
            Directory.CreateDirectory(Path.Combine(outPresetDir, "CMakeFiles"));
            File.WriteAllBytes(Path.Combine(outPresetDir, "CMakeFiles", "test.obj"), new byte[] { 7 });

            PcDeployResult dep1 = DeployToGameFolder("TestGame", gameDir, portDir);
            if (!dep1.Success || dep1.DeployedCount != 2 || dep1.BackedUpCount != 1)
                throw new InvalidOperationException($"PcGameDeployService self-test failed on deploy 1: {dep1.Message}");
            if (!File.Exists(Path.Combine(gameDir, "dinput8.dll")))
                throw new InvalidOperationException("PcGameDeployService self-test failed: dinput8.dll missing after deploy.");
            if (File.Exists(Path.Combine(gameDir, "Engine.pdb")))
                throw new InvalidOperationException("PcGameDeployService self-test failed: .pdb leaked into deploy.");

            // Second deploy must NOT overwrite the original vanilla backup
            byte[] modEngineV2 = Encoding.ASCII.GetBytes("MOD_ENGINE_V2");
            File.WriteAllBytes(Path.Combine(outPresetDir, "Engine.dll"), modEngineV2);
            PcDeployResult dep2 = DeployToGameFolder("TestGame", gameDir, portDir);
            if (!dep2.Success || dep2.BackedUpCount != 0)
                throw new InvalidOperationException("PcGameDeployService self-test failed: re-deploy re-backed-up modded file.");

            PcDeployResult relRes = ExportCleanReleaseZip("TestGame", portDir);
            if (!relRes.Success || string.IsNullOrEmpty(relRes.OutputPath) || !File.Exists(relRes.OutputPath))
                throw new InvalidOperationException("PcGameDeployService self-test failed: export release zip missing.");
            using (ZipArchive zip = ZipFile.OpenRead(relRes.OutputPath))
            {
                var names = zip.Entries.Select(e => e.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (!names.Contains("Engine.dll") || !names.Contains("dinput8.dll") || !names.Contains("README_INSTALL.txt") || names.Count != 3)
                    throw new InvalidOperationException("PcGameDeployService self-test failed: unexpected entries in release zip.");
            }

            PcDeployResult rest = RestoreVanilla(gameDir);
            if (!rest.Success || rest.RestoredCount != 1)
                throw new InvalidOperationException($"PcGameDeployService self-test failed on restore: {rest.Message}");
            if (File.Exists(Path.Combine(gameDir, "dinput8.dll"))
                || File.Exists(Path.Combine(gameDir, ManifestFileName))
                || Directory.Exists(Path.Combine(gameDir, BackupFolderName)))
                throw new InvalidOperationException("PcGameDeployService self-test failed: leftover deploy artifacts after restore.");
            byte[] restoredBytes = File.ReadAllBytes(Path.Combine(gameDir, "Engine.dll"));
            if (!restoredBytes.AsSpan().SequenceEqual(vanillaEngine))
                throw new InvalidOperationException("PcGameDeployService self-test failed: Engine.dll did not restore bit-for-bit.");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static List<string> EnumerateExeCandidatesBounded(string rootDir, int maxDepth)
    {
        var results = new List<string>();
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((rootDir, 0));

        while (queue.Count > 0)
        {
            (string dir, int depth) = queue.Dequeue();
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir, "*.exe", SearchOption.TopDirectoryOnly))
                {
                    results.Add(file);
                }
            }
            catch { }

            if (depth >= maxDepth) continue;

            try
            {
                foreach (string sub in Directory.EnumerateDirectories(dir, "*", SearchOption.TopDirectoryOnly))
                {
                    string name = Path.GetFileName(sub);
                    if (SkipScanSubdirs.Contains(name)) continue;
                    queue.Enqueue((sub, depth + 1));
                }
            }
            catch { }
        }

        return results;
    }

    private static int ScoreExeCandidate(string relativePath, string fileName, long sizeBytes, string folderTitle, string arch)
    {
        int score = 0;
        string lowerName = fileName.ToLowerInvariant();
        string lowerRel = relativePath.ToLowerInvariant();
        int slashCount = lowerRel.Count(c => c == '/');

        if (slashCount == 0) score += 25;
        else if (slashCount == 1)
        {
            string firstDir = lowerRel.Split('/')[0];
            score += PreferredExeDirs.Contains(firstDir, StringComparer.OrdinalIgnoreCase) ? 20 : 5;
        }

        if (sizeBytes >= 1024 * 1024) score += 30;
        else if (sizeBytes >= 256 * 1024) score += 15;

        string compactFolder = new(folderTitle.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        string compactExe = new(Path.GetFileNameWithoutExtension(lowerName).Where(char.IsLetterOrDigit).ToArray());
        if (compactFolder.Length >= 3 && compactExe.Length >= 3
            && (compactFolder.Contains(compactExe, StringComparison.Ordinal) || compactExe.Contains(compactFolder, StringComparison.Ordinal)))
        {
            score += 35;
        }

        foreach (string hint in UtilityExeHints)
        {
            if (lowerName.Contains(hint, StringComparison.Ordinal))
            {
                score -= hint is "launcher" or "config" ? 20 : 60;
            }
        }

        if (arch is "x86" or "x64") score += 10;
        return score;
    }

    private static bool IsRedistDll(string fileName)
    {
        string lower = fileName.ToLowerInvariant();
        return RedistDllPrefixes.Any(p => lower.StartsWith(p, StringComparison.Ordinal));
    }

    private static List<(string RelativePath, string FullPath, long SizeBytes)> CollectStageFiles(string rootDir, string currentDir)
    {
        var results = new List<(string RelativePath, string FullPath, long SizeBytes)>();
        try
        {
            foreach (string file in Directory.EnumerateFiles(currentDir, "*", SearchOption.TopDirectoryOnly)
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                string name = Path.GetFileName(file);
                if (IsSkippedStageFile(name)) continue;
                string rel = NormalizeRelPath(Path.GetRelativePath(rootDir, file));
                results.Add((rel, file, SafeLen(file)));
            }

            foreach (string sub in Directory.EnumerateDirectories(currentDir, "*", SearchOption.TopDirectoryOnly)
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                string name = Path.GetFileName(sub);
                if (SkippedStageDirs.Contains(name)) continue;
                results.AddRange(CollectStageFiles(rootDir, sub));
            }
        }
        catch { }

        return results;
    }

    private static bool IsSkippedStageFile(string fileName)
        => SkippedStageFileNames.Contains(fileName)
           || SkippedStageExtensions.Contains(Path.GetExtension(fileName));

    private static void TrackMissingAncestorDirs(string rootDir, string targetDir, HashSet<string> createdDirs)
    {
        string normRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar);
        string? cur = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar);
        while (!string.IsNullOrEmpty(cur) && !string.Equals(cur, normRoot, StringComparison.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(cur))
            {
                string rel = NormalizeRelPath(Path.GetRelativePath(normRoot, cur));
                if (!string.IsNullOrWhiteSpace(rel) && rel != ".")
                {
                    createdDirs.Add(rel);
                }
            }
            cur = Path.GetDirectoryName(cur)?.TrimEnd(Path.DirectorySeparatorChar);
        }
    }

    private static void TryDeleteEmptyDirectoriesRecursive(string dir)
    {
        if (!Directory.Exists(dir)) return;
        try
        {
            foreach (string sub in Directory.EnumerateDirectories(dir))
            {
                TryDeleteEmptyDirectoriesRecursive(sub);
            }
            if (!Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir);
            }
        }
        catch { }
    }

    private static PcDeployManifest? TryReadDeployManifest(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<PcDeployManifest>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    private static string ResolveSafeUnderRoot(string rootDir, string relativePath, string? subRoot = null)
    {
        string anchor = Path.GetFullPath(subRoot ?? rootDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string combined = Path.GetFullPath(Path.Combine(anchor, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!combined.StartsWith(anchor, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Unsafe relative path outside root: {relativePath}");
        }
        return combined;
    }

    private static string NormalizeRelPath(string path)
        => path.Replace('\\', '/').TrimStart('.', '/');

    private static string ComputeSha256Hex(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static void WriteJsonAtomic<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, JsonOptions) + "\n");
        File.Move(tmp, path, overwrite: true);
    }

    private static string SanitizeSlug(string title)
    {
        var sb = new StringBuilder(title.Length);
        foreach (char c in title.Trim())
        {
            sb.Append(char.IsLetterOrDigit(c) ? c : '_');
        }
        string clean = sb.ToString().Trim('_');
        return string.IsNullOrWhiteSpace(clean) ? "PCGame" : clean;
    }

    private static long SafeLen(string path)
    {
        try { return new FileInfo(path).Length; } catch { return 0; }
    }
}
