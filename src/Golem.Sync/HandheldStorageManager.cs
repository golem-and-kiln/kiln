using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Golem.Sync;

public sealed class PlaySettings
{
    public string DeviceAlias { get; set; } = Environment.MachineName;
    public int HttpPort { get; set; } = GolemSyncDefaults.DefaultPlayPort;
    public bool DeveloperMode { get; set; }
    public bool VerbosePcPortTerminal { get; set; } = false;
    public string ReleaseChannel { get; set; } = "stable";
    public string ManualBuildHost { get; set; } = "";
    public int ManualBuildPort { get; set; } = GolemSyncDefaults.DefaultBuildPort;
    public string CustomProtonPath { get; set; } = "";
    public string SelectedProtonVersion { get; set; } = "proton-latest";
    public string InstalledProtonLatestTag { get; set; } = "";
    public Dictionary<string, bool> PreferProtonByGame { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool AutoUpdateOnLaunch { get; set; } = true;
    public string UpdateGitHubRepo { get; set; } = "Golem-and-Kiln/golem";
    public string UpdateReleaseTag { get; set; } = "golem-v0.1.0-beta";
    public string CatalogGitHubOrg { get; set; } = "Golem-and-Kiln";
    public string DevicePeerId { get; set; } = "";
    public string PairedBuildPeerId { get; set; } = "";
    public string PairedBuildAlias { get; set; } = "";
    public string PairedBuildHost { get; set; } = "";
    public int PairedBuildPort { get; set; } = GolemSyncDefaults.DefaultBuildPort;
    public string PairedAuthToken { get; set; } = "";
    public bool WiredLinkEnabled { get; set; }
    public string DeveloperConnectionMode { get; set; } = "wireless";
    public string UiScaleMode { get; set; } = "auto";
    public bool SteamShortcutPromptHandled { get; set; }
}

public sealed class ActiveReleasePointer
{
    public string GameId { get; set; } = "";
    public string ActiveVersion { get; set; } = "";
    public string? LastLaunchUtc { get; set; }
    public string? LastLaunchMode { get; set; }
    public int? LastExitCode { get; set; }
}

public sealed class HandheldStorageManager
{
    public const string FileIndexFileName = "file_index.json";
    private const long HardLinkMinBytes = 64 * 1024;
    private readonly object _gate = new();

    public string RootDir { get; }
    public string RomsDir { get; }
    public string ReleasesDir { get; }
    public string SavesDir { get; }
    public string SavesStagingDir { get; }
    public string SavesBackupDir { get; }
    public string SettingsDir { get; }
    public string LogsDir { get; }
    public string BugBundlesDir { get; }
    public string ProtonPrefixDir { get; }
    public string MetadataDir { get; }
    public string ArtworkDir { get; }
    public string ControlsDir { get; }
    public string UpdatesDir { get; }
    public string ProtonRuntimesDir { get; }
    public string PlaySettingsPath { get; }
    public string RomsIndexPath { get; }
    public string UpdateStatePath { get; }

    public PlaySettings Settings { get; private set; }

    public static string ResolveRootDir(string? explicitRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot))
        {
            return Path.GetFullPath(explicitRoot);
        }

        if (OperatingSystem.IsLinux())
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string preferred = Path.Combine(home, "Golem");
            string legacy = Path.Combine(home, "GolemPlay");
            if (Directory.Exists(preferred)) return preferred;
            if (Directory.Exists(legacy)) return legacy;
            return preferred;
        }

        string winPreferred = Path.Combine(AppContext.BaseDirectory, "GolemData");
        string winLegacy = Path.Combine(AppContext.BaseDirectory, "GolemPlayData");
        if (Directory.Exists(winPreferred)) return winPreferred;
        if (Directory.Exists(winLegacy)) return winLegacy;
        return winPreferred;
    }

    public HandheldStorageManager(string? explicitRoot = null)
    {
        RootDir = ResolveRootDir(explicitRoot);

        RomsDir = Path.Combine(RootDir, "ROMs");
        ReleasesDir = Path.Combine(RootDir, "releases");
        SavesDir = Path.Combine(RootDir, "Saves");
        SavesStagingDir = Path.Combine(RootDir, "saves_staging");
        SavesBackupDir = Path.Combine(RootDir, "saves_backup");
        SettingsDir = Path.Combine(RootDir, "settings");
        LogsDir = Path.Combine(RootDir, "logs");
        BugBundlesDir = Path.Combine(RootDir, "bug_bundles");
        ProtonPrefixDir = Path.Combine(RootDir, "proton_prefix");
        MetadataDir = Path.Combine(RootDir, "metadata");
        ArtworkDir = Path.Combine(RootDir, "artwork");
        ControlsDir = Path.Combine(RootDir, "controls");
        UpdatesDir = Path.Combine(RootDir, ".updates");
        ProtonRuntimesDir = Path.Combine(RootDir, "proton");
        PlaySettingsPath = Path.Combine(RootDir, "play_settings.json");
        RomsIndexPath = Path.Combine(RomsDir, "roms_index.json");
        UpdateStatePath = Path.Combine(RootDir, "update_state.json");

        MigrateLegacyFolderLayout();
        EnsureDirectories();
        Settings = LoadSettings();
    }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(RootDir);
        Directory.CreateDirectory(RomsDir);
        Directory.CreateDirectory(ReleasesDir);
        Directory.CreateDirectory(SavesDir);
        Directory.CreateDirectory(SavesStagingDir);
        Directory.CreateDirectory(SavesBackupDir);
        Directory.CreateDirectory(SettingsDir);
        Directory.CreateDirectory(LogsDir);
        Directory.CreateDirectory(BugBundlesDir);
        Directory.CreateDirectory(ProtonPrefixDir);
        Directory.CreateDirectory(MetadataDir);
        Directory.CreateDirectory(ArtworkDir);
        Directory.CreateDirectory(ControlsDir);
        Directory.CreateDirectory(UpdatesDir);
        Directory.CreateDirectory(ProtonRuntimesDir);
    }

    private void MigrateLegacyFolderLayout()
    {
        if (!Directory.Exists(RootDir)) return;
        try
        {
            MigrateLegacyTopFolder("roms", "ROMs");
            MigrateLegacyTopFolder("saves", "Saves");

            if (Directory.Exists(SavesDir))
            {
                foreach (string gameSaveDir in Directory.EnumerateDirectories(SavesDir))
                {
                    string gameId = Path.GetFileName(gameSaveDir);
                    if (string.IsNullOrWhiteSpace(gameId) || gameId.StartsWith('.')) continue;

                    string legacyMemcard = Path.Combine(gameSaveDir, "memcard");
                    if (Directory.Exists(legacyMemcard))
                    {
                        MoveDirectoryContentsNonDestructive(legacyMemcard, gameSaveDir);
                        DeleteDirectoryIfEmptyTree(legacyMemcard);
                    }

                    string legacyOrigin = Path.Combine(gameSaveDir, "save_origin.json");
                    if (File.Exists(legacyOrigin))
                    {
                        string newOrigin = GetSaveOriginPath(gameId);
                        Directory.CreateDirectory(Path.GetDirectoryName(newOrigin)!);
                        if (!File.Exists(newOrigin))
                        {
                            File.Move(legacyOrigin, newOrigin);
                        }
                        else
                        {
                            try { File.Delete(legacyOrigin); } catch { }
                        }
                    }
                }
            }
        }
        catch
        {
        }
    }

    private void MigrateLegacyTopFolder(string legacyName, string targetName)
    {
        string targetPath = Path.Combine(RootDir, targetName);
        if (OperatingSystem.IsLinux())
        {
            string legacyPath = Path.Combine(RootDir, legacyName);
            if (!Directory.Exists(legacyPath)) return;

            if (!Directory.Exists(targetPath))
            {
                Directory.Move(legacyPath, targetPath);
            }
            else
            {
                MoveDirectoryContentsNonDestructive(legacyPath, targetPath);
                DeleteDirectoryIfEmptyTree(legacyPath);
            }
            return;
        }

        // Windows filesystem is case-insensitive: normalize exact folder casing via a two-step rename.
        foreach (string existing in Directory.EnumerateDirectories(RootDir))
        {
            string existingName = Path.GetFileName(existing);
            if (string.Equals(existingName, targetName, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(existingName, targetName, StringComparison.Ordinal))
            {
                string tmp = Path.Combine(RootDir, $".tmp_{legacyName}_case_{Guid.NewGuid():N}");
                Directory.Move(existing, tmp);
                Directory.Move(tmp, targetPath);
                break;
            }
        }
    }

    private static void MoveDirectoryContentsNonDestructive(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (string file in Directory.EnumerateFiles(srcDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(srcDir, file);
            string dest = Path.Combine(dstDir, rel);
            string? parent = Path.GetDirectoryName(dest);
            if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);
            if (!File.Exists(dest))
            {
                File.Move(file, dest);
            }
            else if (File.GetLastWriteTimeUtc(file) > File.GetLastWriteTimeUtc(dest))
            {
                File.Copy(file, dest, overwrite: true);
                File.SetLastWriteTimeUtc(dest, File.GetLastWriteTimeUtc(file));
                try { File.Delete(file); } catch { }
            }
            else
            {
                try { File.Delete(file); } catch { }
            }
        }
    }

    private static void DeleteDirectoryIfEmptyTree(string dir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (string sub in Directory.EnumerateDirectories(dir))
        {
            DeleteDirectoryIfEmptyTree(sub);
        }
        if (!Directory.EnumerateFileSystemEntries(dir).Any())
        {
            try { Directory.Delete(dir); } catch { }
        }
    }

    public PlaySettings LoadSettings()
    {
        lock (_gate)
        {
            if (File.Exists(PlaySettingsPath))
            {
                try
                {
                    var loaded = JsonSerializer.Deserialize<PlaySettings>(File.ReadAllText(PlaySettingsPath), GolemSyncDefaults.JsonOptions);
                    if (loaded is not null)
                    {
                        if (string.IsNullOrWhiteSpace(loaded.DeviceAlias))
                            loaded.DeviceAlias = Environment.MachineName;
                        if (loaded.HttpPort <= 0)
                            loaded.HttpPort = GolemSyncDefaults.DefaultPlayPort;
                        if (loaded.ManualBuildPort <= 0)
                            loaded.ManualBuildPort = GolemSyncDefaults.DefaultBuildPort;
                        bool migrated = false;
                        if (string.IsNullOrWhiteSpace(loaded.UpdateGitHubRepo)
                            || string.Equals(loaded.UpdateGitHubRepo.Trim(), "sheeshfr-mods/golem", StringComparison.OrdinalIgnoreCase))
                        {
                            loaded.UpdateGitHubRepo = "Golem-and-Kiln/golem";
                            migrated = true;
                        }
                        if (string.IsNullOrWhiteSpace(loaded.UpdateReleaseTag)
                            || string.Equals(loaded.UpdateReleaseTag.Trim(), "golem-play-v0.1.0-beta", StringComparison.OrdinalIgnoreCase))
                        {
                            loaded.UpdateReleaseTag = "golem-v0.1.0-beta";
                            migrated = true;
                        }
                        if (string.IsNullOrWhiteSpace(loaded.CatalogGitHubOrg)
                            || string.Equals(loaded.CatalogGitHubOrg.Trim(), "sheeshfr-mods", StringComparison.OrdinalIgnoreCase))
                        {
                            loaded.CatalogGitHubOrg = "Golem-and-Kiln";
                            migrated = true;
                        }
                        loaded.DeveloperConnectionMode = string.Equals(loaded.DeveloperConnectionMode?.Trim(), "wired", StringComparison.OrdinalIgnoreCase)
                            ? "wired"
                            : "wireless";
                        if (string.IsNullOrWhiteSpace(loaded.SelectedProtonVersion))
                            loaded.SelectedProtonVersion = "proton-latest";
                        if (string.IsNullOrWhiteSpace(loaded.DevicePeerId))
                        {
                            loaded.DevicePeerId = Guid.NewGuid().ToString("N")[..12];
                            migrated = true;
                        }
                        if (migrated)
                        {
                            Settings = loaded;
                            SaveSettings(loaded);
                        }
                        Settings = loaded;
                        return loaded;
                    }
                }
                catch
                {
                }
            }

            var fresh = new PlaySettings
            {
                DevicePeerId = Guid.NewGuid().ToString("N")[..12]
            };
            Settings = fresh;
            SaveSettings(fresh);
            return fresh;
        }
    }

    public void SaveSettings(PlaySettings settings)
    {
        lock (_gate)
        {
            Settings = settings;
            Directory.CreateDirectory(RootDir);
            File.WriteAllText(PlaySettingsPath, JsonSerializer.Serialize(settings, GolemSyncDefaults.JsonOptions));
        }
    }

    public long GetFreeSpaceBytes()
    {
        try
        {
            return new DriveInfo(RootDir).AvailableFreeSpace;
        }
        catch
        {
            try
            {
                string? root = Path.GetPathRoot(RootDir);
                if (!string.IsNullOrWhiteSpace(root))
                {
                    return new DriveInfo(root).AvailableFreeSpace;
                }
            }
            catch
            {
            }
        }
        return 0;
    }

    public UpdateStateRecord LoadUpdateState()
    {
        lock (_gate)
        {
            if (File.Exists(UpdateStatePath))
            {
                try
                {
                    var loaded = JsonSerializer.Deserialize<UpdateStateRecord>(File.ReadAllText(UpdateStatePath), GolemSyncDefaults.JsonOptions);
                    if (loaded is not null) return loaded;
                }
                catch
                {
                }
            }
            return new UpdateStateRecord();
        }
    }

    public void SaveUpdateState(UpdateStateRecord state)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(RootDir);
            File.WriteAllText(UpdateStatePath, JsonSerializer.Serialize(state, GolemSyncDefaults.JsonOptions));
        }
    }

    public string GetGameMemcardDir(string gameId)
    {
        string safeId = SyncPathHelper.SanitizeSegment(gameId);
        string dir = Path.Combine(SavesDir, safeId);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string GetGameStagingDir(string gameId)
    {
        string safeId = SyncPathHelper.SanitizeSegment(gameId);
        string dir = Path.Combine(SavesStagingDir, safeId);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string GetGameBackupDir(string gameId)
    {
        string safeId = SyncPathHelper.SanitizeSegment(gameId);
        string dir = Path.Combine(SavesBackupDir, safeId);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string GetGameSettingsFile(string gameId)
    {
        string safeId = SyncPathHelper.SanitizeSegment(gameId);
        string dir = Path.Combine(SettingsDir, safeId);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "settings.json");
    }

    public string GetGameLogPath(string gameId)
    {
        string safeId = SyncPathHelper.SanitizeSegment(gameId);
        string dir = Path.Combine(LogsDir, safeId);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "port.log");
    }

    public string GetGameBugBundleDir(string gameId)
    {
        string safeId = SyncPathHelper.SanitizeSegment(gameId);
        string dir = Path.Combine(BugBundlesDir, safeId);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string GetGameInGameReportsDir(string gameId)
    {
        string dir = Path.Combine(GetGameBugBundleDir(gameId), "in_game_reports");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string GetProtonPrefixDir(string gameId)
    {
        string safeId = SyncPathHelper.SanitizeSegment(gameId);
        string dir = Path.Combine(ProtonPrefixDir, safeId);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public RomCheckResponse CheckRom(RomCheckRequest req)
    {
        lock (_gate)
        {
            List<RomVaultEntry> entries = LoadRomsIndex();
            if (!string.IsNullOrWhiteSpace(req.Sha256))
            {
                RomVaultEntry? byHash = entries.FirstOrDefault(e =>
                    string.Equals(e.Sha256, req.Sha256, StringComparison.OrdinalIgnoreCase));
                if (byHash is not null)
                {
                    string abs = SyncPathHelper.GetSafeSubPath(RomsDir, byHash.RelativePath);
                    if (File.Exists(abs))
                    {
                        return new RomCheckResponse { Exists = true, StoredPath = abs, Sha256 = byHash.Sha256 };
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(req.FileName))
            {
                string safeName = SyncPathHelper.SanitizeSegment(Path.GetFileName(req.FileName));
                if (!string.IsNullOrWhiteSpace(req.GameId))
                {
                    string safeGame = SyncPathHelper.SanitizeSegment(req.GameId);
                    string gameCandidate = Path.Combine(RomsDir, safeGame, safeName);
                    if (File.Exists(gameCandidate))
                    {
                        string actualSha = SyncPathHelper.ComputeSha256(gameCandidate);
                        if (string.IsNullOrWhiteSpace(req.Sha256) || string.Equals(actualSha, req.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            return new RomCheckResponse { Exists = true, StoredPath = gameCandidate, Sha256 = actualSha };
                        }
                    }
                }

                string plat = SyncPathHelper.SanitizeSegment(string.IsNullOrWhiteSpace(req.Platform) ? "other" : req.Platform.ToLowerInvariant());
                string candidate = Path.Combine(RomsDir, plat, safeName);
                if (File.Exists(candidate))
                {
                    string actualSha = SyncPathHelper.ComputeSha256(candidate);
                    if (string.IsNullOrWhiteSpace(req.Sha256) || string.Equals(actualSha, req.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        return new RomCheckResponse { Exists = true, StoredPath = candidate, Sha256 = actualSha };
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(req.Platform) &&
                !string.Equals(req.Platform, "pc", StringComparison.OrdinalIgnoreCase))
            {
                List<AppraisedRomFile> scanned = RomAppraisalService.ScanRomsFolder(RomsDir);
                RomPairingResult? match = RomAppraisalService.FindBestRomForProject(
                    scanned,
                    new RomProjectCandidate
                    {
                        GameId = req.GameId ?? "",
                        Platform = req.Platform ?? "",
                        RomFileName = req.FileName,
                        RomSha256 = req.Sha256
                    });
                if (match is not null && File.Exists(match.Rom.FullPath))
                {
                    return new RomCheckResponse
                    {
                        Exists = true,
                        StoredPath = match.Rom.FullPath
                    };
                }
            }

            return new RomCheckResponse { Exists = false };
        }
    }

    public async Task<RomVaultEntry> ReceiveRomStreamAsync(
        Stream body,
        string platform,
        string fileName,
        string? expectedSha256,
        string? gameId = null,
        CancellationToken ct = default,
        TransferPauseGate? pauseGate = null)
    {
        string safePlatform = SyncPathHelper.SanitizeSegment(string.IsNullOrWhiteSpace(platform) ? "other" : platform.ToLowerInvariant());
        string safeFile = SyncPathHelper.SanitizeSegment(Path.GetFileName(fileName), "rom.bin");
        string derivedGame = !string.IsNullOrWhiteSpace(gameId)
            ? gameId
            : SyncPathHelper.SlugifyGameId(Path.GetFileNameWithoutExtension(safeFile));
        string safeGameFolder = SyncPathHelper.SanitizeSegment(derivedGame, safePlatform);
        string gameRomDir = Path.Combine(RomsDir, safeGameFolder);
        Directory.CreateDirectory(gameRomDir);

        string destPath = Path.Combine(gameRomDir, safeFile);
        string tmpPath = Path.Combine(gameRomDir, $".tmp_{Guid.NewGuid():N}_{safeFile}");

        try
        {
            await using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, useAsync: true))
            {
                await CopyStreamWithPauseAsync(body, fs, 256 * 1024, pauseGate, ct).ConfigureAwait(false);
            }

            string actualSha = await SyncPathHelper.ComputeSha256Async(tmpPath, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(expectedSha256) &&
                !string.Equals(actualSha, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"ROM SHA-256 mismatch: expected {expectedSha256}, got {actualSha}.");
            }

            if (File.Exists(destPath))
            {
                File.Delete(destPath);
            }
            File.Move(tmpPath, destPath);

            var entry = new RomVaultEntry
            {
                GameId = safeGameFolder,
                Platform = safePlatform,
                FileName = safeFile,
                RelativePath = SyncPathHelper.NormalizeForwardSlashes(Path.GetRelativePath(RomsDir, destPath)),
                Sha256 = actualSha,
                SizeBytes = new FileInfo(destPath).Length,
                AddedAtUtc = DateTime.UtcNow.ToString("O")
            };

            lock (_gate)
            {
                List<RomVaultEntry> entries = LoadRomsIndex();
                entries.RemoveAll(e =>
                    string.Equals(e.RelativePath, entry.RelativePath, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(e.Sha256, entry.Sha256, StringComparison.OrdinalIgnoreCase));
                entries.Add(entry);
                SaveRomsIndex(entries);
            }

            return entry;
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }
    }

    public string? ResolveRomPath(ReleaseManifest? manifest)
    {
        if (manifest is null) return null;
        lock (_gate)
        {
            List<RomVaultEntry> entries = LoadRomsIndex();
            if (!string.IsNullOrWhiteSpace(manifest.RomSha256))
            {
                RomVaultEntry? match = entries.FirstOrDefault(e =>
                    string.Equals(e.Sha256, manifest.RomSha256, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    string abs = SyncPathHelper.GetSafeSubPath(RomsDir, match.RelativePath);
                    if (File.Exists(abs)) return abs;
                }
            }

            string gameFolder = SyncPathHelper.SanitizeSegment(
                !string.IsNullOrWhiteSpace(manifest.GameId)
                    ? manifest.GameId
                    : SyncPathHelper.SlugifyGameId(manifest.GameTitle));

            if (!string.IsNullOrWhiteSpace(manifest.RomFileName))
            {
                string romName = Path.GetFileName(manifest.RomFileName);
                string byGameExact = Path.Combine(RomsDir, gameFolder, romName);
                if (File.Exists(byGameExact)) return byGameExact;
            }

            string gameRomDir = Path.Combine(RomsDir, gameFolder);
            if (Directory.Exists(gameRomDir))
            {
                string? manualDrop = Directory.EnumerateFiles(gameRomDir, "*", SearchOption.TopDirectoryOnly)
                    .Where(f => !Path.GetFileName(f).StartsWith('.') && SyncPathHelper.IsRetailMediaFile(f))
                    .FirstOrDefault();
                if (manualDrop is not null) return manualDrop;
            }

            if (!string.IsNullOrWhiteSpace(manifest.RomFileName))
            {
                string safePlat = SyncPathHelper.SanitizeSegment(string.IsNullOrWhiteSpace(manifest.Platform) ? "other" : manifest.Platform.ToLowerInvariant());
                string direct = Path.Combine(RomsDir, safePlat, Path.GetFileName(manifest.RomFileName));
                if (File.Exists(direct)) return direct;

                RomVaultEntry? byName = entries.FirstOrDefault(e =>
                    string.Equals(e.FileName, Path.GetFileName(manifest.RomFileName), StringComparison.OrdinalIgnoreCase));
                if (byName is not null)
                {
                    string abs = SyncPathHelper.GetSafeSubPath(RomsDir, byName.RelativePath);
                    if (File.Exists(abs)) return abs;
                }
            }

            if (!string.Equals(manifest.Platform, "pc", StringComparison.OrdinalIgnoreCase))
            {
                List<AppraisedRomFile> scanned = RomAppraisalService.ScanRomsFolder(RomsDir);
                RomPairingResult? match = RomAppraisalService.FindBestRomForProject(
                    scanned,
                    new RomProjectCandidate
                    {
                        GameId = manifest.GameId,
                        Title = manifest.GameTitle,
                        DisplayTitle = manifest.Metadata?.DisplayTitle ?? manifest.GameTitle,
                        Platform = manifest.Platform,
                        RomFileName = manifest.RomFileName,
                        RomSha256 = manifest.RomSha256
                    });
                if (match is not null && File.Exists(match.Rom.FullPath))
                {
                    return match.Rom.FullPath;
                }
            }
        }
        return null;
    }

    public async Task<ReleaseFileIndex?> GetInstalledFileIndexAsync(string gameId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(gameId)) return null;
        string safeId = SyncPathHelper.SanitizeSegment(gameId);
        InstalledGameState? game = GetInstalledGames()
            .FirstOrDefault(g => string.Equals(g.GameId, safeId, StringComparison.OrdinalIgnoreCase));
        if (game is null || string.IsNullOrWhiteSpace(game.ActiveReleaseDir) || !Directory.Exists(game.ActiveReleaseDir))
        {
            return null;
        }

        string activeDir = game.ActiveReleaseDir;
        string activeVersion = game.ActiveVersion;
        string indexPath = Path.Combine(activeDir, FileIndexFileName);

        // Restore any orphaned .win_dxvk_disabled files left behind if a Proton game crashed/was killed
        try
        {
            foreach (string disabledFile in Directory.EnumerateFiles(activeDir, "*.win_dxvk_disabled", SearchOption.AllDirectories))
            {
                string originalFile = disabledFile[..^".win_dxvk_disabled".Length];
                if (!File.Exists(originalFile))
                {
                    try { File.Move(disabledFile, originalFile); } catch { }
                }
            }
        }
        catch
        {
        }

        if (File.Exists(indexPath))
        {
            try
            {
                string json = await File.ReadAllTextAsync(indexPath, ct).ConfigureAwait(false);
                ReleaseFileIndex? existing = JsonSerializer.Deserialize<ReleaseFileIndex>(json, GolemSyncDefaults.JsonOptions);
                if (existing is { Files.Count: > 0 }
                    && (string.IsNullOrWhiteSpace(existing.Version)
                        || string.Equals(existing.Version, activeVersion, StringComparison.OrdinalIgnoreCase)))
                {
                    DateTime indexTimeUtc = DateTimeOffset.TryParse(existing.GeneratedAtUtc, out DateTimeOffset parsedGen)
                        ? parsedGen.UtcDateTime
                        : File.GetLastWriteTimeUtc(indexPath);
                    DateTime indexCutoffUtc = indexTimeUtc.AddSeconds(2);

                    var verifiedFiles = new List<ReleaseFileEntry>(existing.Files.Count);
                    foreach (ReleaseFileEntry entry in existing.Files)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (string.IsNullOrWhiteSpace(entry.Path)) continue;

                        string fullPath;
                        try
                        {
                            fullPath = SyncPathHelper.GetSafeSubPath(activeDir, entry.Path);
                        }
                        catch
                        {
                            continue;
                        }

                        var fi = new FileInfo(fullPath);
                        if (!fi.Exists || fi.Length != entry.SizeBytes)
                        {
                            // Omitting missing or size-mutated files forces Kiln to include them in the delta ZIP.
                            continue;
                        }

                        string sha = entry.Sha256;
                        if (fi.LastWriteTimeUtc > indexCutoffUtc && fi.Length <= 32L * 1024 * 1024)
                        {
                            try
                            {
                                sha = await SyncPathHelper.ComputeSha256Async(fullPath, ct).ConfigureAwait(false);
                            }
                            catch
                            {
                                continue;
                            }
                        }

                        verifiedFiles.Add(new ReleaseFileEntry
                        {
                            Path = SyncPathHelper.NormalizeForwardSlashes(entry.Path),
                            SizeBytes = fi.Length,
                            Sha256 = sha
                        });
                    }

                    if (verifiedFiles.Count > 0)
                    {
                        return new ReleaseFileIndex
                        {
                            GameId = safeId,
                            Version = activeVersion,
                            PortVersion = existing.PortVersion,
                            GeneratedAtUtc = existing.GeneratedAtUtc,
                            Files = verifiedFiles
                        };
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }
        }

        // Legacy install without file_index.json: compute once from installed files and cache to disk.
        var enumOpts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        var toIndex = new List<(string FullPath, string RelPath, long SizeBytes)>();
        foreach (string file in Directory.EnumerateFiles(activeDir, "*", enumOpts))
        {
            ct.ThrowIfCancellationRequested();
            string rel = SyncPathHelper.NormalizeForwardSlashes(Path.GetRelativePath(activeDir, file));
            if (string.IsNullOrWhiteSpace(rel)) continue;
            if (string.Equals(rel, "manifest.json", StringComparison.OrdinalIgnoreCase)
                || string.Equals(rel, FileIndexFileName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(rel, "active.json", StringComparison.OrdinalIgnoreCase)
                || rel.EndsWith(".win_dxvk_disabled", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string[] segments = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Any(seg => seg.StartsWith('.') || string.Equals(seg, "userdata", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            try
            {
                long len = new FileInfo(file).Length;
                toIndex.Add((file, rel, len));
            }
            catch
            {
            }
        }

        if (toIndex.Count == 0) return null;

        var entries = new ReleaseFileEntry?[toIndex.Count];
        int workers = Math.Clamp(Environment.ProcessorCount, 2, 6);
        await Parallel.ForEachAsync(
            Enumerable.Range(0, toIndex.Count),
            new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = ct },
            async (i, itemCt) =>
            {
                (string fullPath, string relPath, long sizeBytes) = toIndex[i];
                try
                {
                    string sha = await SyncPathHelper.ComputeSha256Async(fullPath, itemCt).ConfigureAwait(false);
                    entries[i] = new ReleaseFileEntry
                    {
                        Path = relPath,
                        SizeBytes = sizeBytes,
                        Sha256 = sha
                    };
                }
                catch
                {
                }
            }).ConfigureAwait(false);

        var fileList = entries.Where(e => e is not null).Cast<ReleaseFileEntry>().ToList();
        if (fileList.Count == 0) return null;
        fileList.Sort((a, b) => StringComparer.Ordinal.Compare(a.Path, b.Path));

        var index = new ReleaseFileIndex
        {
            GameId = safeId,
            Version = activeVersion,
            PortVersion = game.PortVersion,
            GeneratedAtUtc = DateTime.UtcNow.ToString("O"),
            Files = fileList
        };

        try
        {
            string tmpIdx = Path.Combine(activeDir, $".{FileIndexFileName}.{Guid.NewGuid():N}.tmp");
            await File.WriteAllTextAsync(
                tmpIdx,
                JsonSerializer.Serialize(index, GolemSyncDefaults.CompactJsonOptions),
                ct).ConfigureAwait(false);
            File.Move(tmpIdx, indexPath, overwrite: true);
        }
        catch
        {
        }

        return index;
    }

    public async Task<ReleaseManifest> ReceiveReleaseZipAsync(
        Stream body,
        CancellationToken ct = default,
        TransferPauseGate? pauseGate = null)
    {
        Directory.CreateDirectory(ReleasesDir);
        string tmpZip = Path.Combine(ReleasesDir, $".upload_{Guid.NewGuid():N}.zip");
        string? tmpExtract = null;
        string? tmpMerged = null;
        string? backupOldDir = null;

        try
        {
            await using (var fs = new FileStream(tmpZip, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, useAsync: true))
            {
                await CopyStreamWithPauseAsync(body, fs, 256 * 1024, pauseGate, ct).ConfigureAwait(false);
            }

            if (pauseGate is not null) await pauseGate.WaitIfPausedAsync(ct).ConfigureAwait(false);

            tmpExtract = Path.Combine(ReleasesDir, $".unpack_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpExtract);

            using (ZipArchive zip = ZipFile.OpenRead(tmpZip))
            {
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (pauseGate is not null) await pauseGate.WaitIfPausedAsync(ct).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(entry.Name)) continue;

                    if (SyncPathHelper.IsRetailMediaFile(entry.FullName))
                    {
                        throw new InvalidDataException($"Rejected RC bundle: retail media '{entry.FullName}' is forbidden in release archives.");
                    }

                    string dest = SyncPathHelper.GetSafeSubPath(tmpExtract, entry.FullName);
                    string? parent = Path.GetDirectoryName(dest);
                    if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);

                    await using Stream es = entry.Open();
                    await using var outFs = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);
                    await CopyStreamWithPauseAsync(es, outFs, 65536, pauseGate, ct).ConfigureAwait(false);
                }
            }

            string manifestPath = Path.Combine(tmpExtract, "manifest.json");
            if (!File.Exists(manifestPath))
            {
                throw new InvalidDataException("Invalid RC bundle: missing manifest.json.");
            }

            ReleaseManifest? manifest = JsonSerializer.Deserialize<ReleaseManifest>(
                await File.ReadAllTextAsync(manifestPath, ct).ConfigureAwait(false),
                GolemSyncDefaults.JsonOptions);
            if (manifest is null || string.IsNullOrWhiteSpace(manifest.GameTitle))
            {
                throw new InvalidDataException("Invalid RC bundle: manifest.json is empty or missing gameTitle.");
            }

            if (string.IsNullOrWhiteSpace(manifest.GameId))
            {
                manifest.GameId = SyncPathHelper.SlugifyGameId(manifest.GameTitle);
            }
            manifest.GameId = SyncPathHelper.SanitizeSegment(manifest.GameId);
            manifest.Version = SyncPathHelper.SanitizeSegment(string.IsNullOrWhiteSpace(manifest.Version)
                ? $"rc-{DateTime.UtcNow:yyyyMMdd-HHmmss}"
                : manifest.Version);

            string gameRoot = Path.Combine(ReleasesDir, manifest.GameId);
            Directory.CreateDirectory(gameRoot);
            string targetVersionDir = Path.Combine(gameRoot, manifest.Version);

            if (manifest.IsDelta)
            {
                string indexPath = Path.Combine(tmpExtract, FileIndexFileName);
                if (!File.Exists(indexPath))
                {
                    throw new InvalidDataException("Invalid delta RC bundle: missing file_index.json.");
                }

                ReleaseFileIndex? targetIndex = JsonSerializer.Deserialize<ReleaseFileIndex>(
                    await File.ReadAllTextAsync(indexPath, ct).ConfigureAwait(false),
                    GolemSyncDefaults.JsonOptions);
                if (targetIndex is null || targetIndex.Files is null)
                {
                    throw new InvalidDataException("Invalid delta RC bundle: file_index.json could not be parsed.");
                }

                if (string.IsNullOrWhiteSpace(manifest.BaseVersion))
                {
                    throw new InvalidDataException("Invalid delta RC bundle: missing baseVersion.");
                }
                string safeBaseVersion = SyncPathHelper.SanitizeSegment(manifest.BaseVersion);
                string baseDir = Path.Combine(gameRoot, safeBaseVersion);
                if (!Directory.Exists(baseDir))
                {
                    throw new InvalidDataException($"Delta base version '{safeBaseVersion}' is not installed for '{manifest.GameId}'.");
                }

                tmpMerged = Path.Combine(gameRoot, $".merge_{Guid.NewGuid():N}");
                Directory.CreateDirectory(tmpMerged);
                File.Copy(manifestPath, Path.Combine(tmpMerged, "manifest.json"), overwrite: true);
                File.Copy(indexPath, Path.Combine(tmpMerged, FileIndexFileName), overwrite: true);

                foreach (ReleaseFileEntry entry in targetIndex.Files)
                {
                    ct.ThrowIfCancellationRequested();
                    string extractedFile = SyncPathHelper.GetSafeSubPath(tmpExtract, entry.Path);
                    string mergedDest = SyncPathHelper.GetSafeSubPath(tmpMerged, entry.Path);
                    string? destParent = Path.GetDirectoryName(mergedDest);
                    if (!string.IsNullOrWhiteSpace(destParent))
                    {
                        Directory.CreateDirectory(destParent);
                    }

                    if (File.Exists(extractedFile))
                    {
                        File.Move(extractedFile, mergedDest, overwrite: true);
                    }
                    else
                    {
                        string baseFile = SyncPathHelper.GetSafeSubPath(baseDir, entry.Path);
                        string disabledSibling = baseFile + ".win_dxvk_disabled";
                        if (!File.Exists(baseFile) && File.Exists(disabledSibling))
                        {
                            try { File.Move(disabledSibling, baseFile); } catch { }
                        }
                        if (!File.Exists(baseFile))
                        {
                            throw new InvalidDataException($"Delta base missing file '{entry.Path}' for '{manifest.GameId}'.");
                        }
                        if (new FileInfo(baseFile).Length != entry.SizeBytes)
                        {
                            if (IsMutableConfigPath(entry.Path, entry.SizeBytes))
                            {
                                File.Copy(baseFile, mergedDest, overwrite: true);
                                continue;
                            }
                            throw new InvalidDataException($"Delta base file size mismatch for '{entry.Path}' in '{manifest.GameId}'.");
                        }
                        LinkOrCopyFile(baseFile, mergedDest, entry.SizeBytes);
                    }
                }

                if (Directory.Exists(targetVersionDir))
                {
                    backupOldDir = Path.Combine(gameRoot, $".old_{Guid.NewGuid():N}");
                    Directory.Move(targetVersionDir, backupOldDir);
                }

                try
                {
                    Directory.Move(tmpMerged, targetVersionDir);
                    tmpMerged = null;
                }
                catch
                {
                    if (backupOldDir is not null && Directory.Exists(backupOldDir) && !Directory.Exists(targetVersionDir))
                    {
                        try { Directory.Move(backupOldDir, targetVersionDir); backupOldDir = null; } catch { }
                    }
                    throw;
                }
            }
            else
            {
                if (Directory.Exists(targetVersionDir))
                {
                    backupOldDir = Path.Combine(gameRoot, $".old_{Guid.NewGuid():N}");
                    Directory.Move(targetVersionDir, backupOldDir);
                }

                try
                {
                    Directory.Move(tmpExtract, targetVersionDir);
                    tmpExtract = null;
                }
                catch
                {
                    if (backupOldDir is not null && Directory.Exists(backupOldDir) && !Directory.Exists(targetVersionDir))
                    {
                        try { Directory.Move(backupOldDir, targetVersionDir); backupOldDir = null; } catch { }
                    }
                    throw;
                }
            }

            EnsureUnixExecutablePermissions(targetVersionDir, manifest);
            if (manifest.Metadata is not null)
            {
                SaveGameMetadata(manifest.GameId, manifest.Metadata);
            }
            if (manifest.DefaultControls is { Count: > 0 })
            {
                SyncCorePortControls(manifest.GameId, manifest.Platform, manifest.DefaultControls);
            }
            string bundledArtDir = Path.Combine(targetVersionDir, "artwork");
            if (Directory.Exists(bundledArtDir))
            {
                foreach (string artFile in Directory.EnumerateFiles(bundledArtDir))
                {
                    string name = Path.GetFileNameWithoutExtension(artFile).ToLowerInvariant();
                    string ext = Path.GetExtension(artFile);
                    if (name is "cover" or "hero")
                    {
                        SaveArtwork(manifest.GameId, name, ext, await File.ReadAllBytesAsync(artFile, ct).ConfigureAwait(false));
                    }
                }
            }
            SaveActivePointer(gameRoot, new ActiveReleasePointer
            {
                GameId = manifest.GameId,
                ActiveVersion = manifest.Version
            }, preserveLaunchStats: true);

            return manifest;
        }
        finally
        {
            try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
            try { if (tmpExtract is not null && Directory.Exists(tmpExtract)) Directory.Delete(tmpExtract, recursive: true); } catch { }
            try { if (tmpMerged is not null && Directory.Exists(tmpMerged)) Directory.Delete(tmpMerged, recursive: true); } catch { }
            try { if (backupOldDir is not null && Directory.Exists(backupOldDir)) Directory.Delete(backupOldDir, recursive: true); } catch { }
        }
    }

    private static bool IsMutableConfigPath(string relPath, long sizeBytes)
    {
        if (sizeBytes >= HardLinkMinBytes) return false;
        string ext = Path.GetExtension(relPath);
        return ext.Equals(".cfg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".ini", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".conf", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task CopyStreamWithPauseAsync(
        Stream source,
        Stream destination,
        int bufferSize,
        TransferPauseGate? pauseGate,
        CancellationToken ct)
    {
        if (pauseGate is null)
        {
            await source.CopyToAsync(destination, bufferSize, ct).ConfigureAwait(false);
            return;
        }

        byte[] buffer = new byte[bufferSize];
        while (true)
        {
            await pauseGate.WaitIfPausedAsync(ct).ConfigureAwait(false);
            int read = await source.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0) break;
            await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
        await destination.FlushAsync(ct).ConfigureAwait(false);
    }

    private static void LinkOrCopyFile(string srcPath, string destPath, long sizeBytes)
    {
        string? parent = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrWhiteSpace(parent))
        {
            Directory.CreateDirectory(parent);
        }
        if (File.Exists(destPath))
        {
            try
            {
                FileAttributes attrs = File.GetAttributes(destPath);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(destPath, attrs & ~FileAttributes.ReadOnly);
                }
            }
            catch
            {
            }
            File.Delete(destPath);
        }

        if (sizeBytes >= HardLinkMinBytes)
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    if (CreateHardLinkW(destPath, srcPath, IntPtr.Zero))
                    {
                        return;
                    }
                }
                else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                {
                    if (PosixLink(srcPath, destPath) == 0)
                    {
                        return;
                    }
                }
            }
            catch
            {
            }
        }

        File.Copy(srcPath, destPath, overwrite: true);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int PosixLink(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string oldpath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string newpath);

    public List<InstalledGameState> GetInstalledGames()
    {
        var results = new List<InstalledGameState>();
        if (!Directory.Exists(ReleasesDir)) return results;

        List<SaveConflictRecord> allConflicts = SaveStagingManager.ListPendingConflicts(SavesStagingDir);

        foreach (string gameDir in Directory.EnumerateDirectories(ReleasesDir))
        {
            string dirName = Path.GetFileName(gameDir);
            if (dirName.StartsWith('.')) continue;

            var versions = Directory.EnumerateDirectories(gameDir)
                .Select(Path.GetFileName)
                .Where(v => !string.IsNullOrWhiteSpace(v) && !v.StartsWith('.'))
                .OrderByDescending(v => v, StringComparer.OrdinalIgnoreCase)
                .Cast<string>()
                .ToList();

            if (versions.Count == 0) continue;

            ActiveReleasePointer? pointer = LoadActivePointer(gameDir);
            string activeVer = pointer is not null && versions.Contains(pointer.ActiveVersion, StringComparer.OrdinalIgnoreCase)
                ? pointer.ActiveVersion
                : versions[0];

            string activeDir = Path.Combine(gameDir, activeVer);
            string manifestPath = Path.Combine(activeDir, "manifest.json");
            if (!File.Exists(manifestPath)) continue;

            ReleaseManifest? manifest = null;
            try
            {
                manifest = JsonSerializer.Deserialize<ReleaseManifest>(File.ReadAllText(manifestPath), GolemSyncDefaults.JsonOptions);
            }
            catch
            {
            }
            if (manifest is null) continue;

            string gameId = string.IsNullOrWhiteSpace(manifest.GameId) ? dirName : manifest.GameId;
            bool hasLinux = !string.IsNullOrWhiteSpace(manifest.LinuxRelativeExe)
                && File.Exists(SyncPathHelper.GetSafeSubPath(activeDir, manifest.LinuxRelativeExe));
            bool hasWin = !string.IsNullOrWhiteSpace(manifest.WindowsRelativeExe)
                && File.Exists(SyncPathHelper.GetSafeSubPath(activeDir, manifest.WindowsRelativeExe));
            string? resolvedRom = ResolveRomPath(manifest);

            string inGameReportsDir = Path.Combine(BugBundlesDir, SyncPathHelper.SanitizeSegment(gameId), "in_game_reports");
            int bugCount = Directory.Exists(inGameReportsDir)
                ? Directory.EnumerateFiles(inGameReportsDir, "*.zip", SearchOption.TopDirectoryOnly).Count()
                : 0;

            string resolvedPortVer = !string.IsNullOrWhiteSpace(manifest.PortVersion)
                ? PortVersionService.Normalize(manifest.PortVersion)
                : (!string.IsNullOrWhiteSpace(manifest.Version) && !manifest.Version.StartsWith("rc-", StringComparison.OrdinalIgnoreCase)
                    ? PortVersionService.Normalize(manifest.Version)
                    : activeVer);
            SaveRevisionState revState = RefreshSaveRevision(gameId);

            results.Add(new InstalledGameState
            {
                GameId = gameId,
                GameTitle = manifest.GameTitle,
                Platform = manifest.Platform,
                ActiveVersion = activeVer,
                PortVersion = resolvedPortVer,
                BinaryHash = manifest.BinaryHash,
                SaveRevision = revState.Revision,
                SaveLastSyncedRevision = revState.LastSyncedRevision,
                SaveCompositeSha256 = revState.CompositeSha256,
                InstalledVersions = versions,
                ActiveReleaseDir = activeDir,
                HasLinuxBinary = hasLinux,
                HasWindowsBinary = hasWin,
                LinuxRelativeExe = manifest.LinuxRelativeExe,
                WindowsRelativeExe = manifest.WindowsRelativeExe,
                RomFileName = manifest.RomFileName,
                RomSha256 = manifest.RomSha256,
                HasRom = resolvedRom is not null,
                ResolvedRomPath = resolvedRom,
                ModCount = manifest.ModFolders.Count,
                ModFolders = manifest.ModFolders,
                PendingConflictCount = allConflicts.Count(c => string.Equals(c.GameId, gameId, StringComparison.OrdinalIgnoreCase)),
                PendingBugReportCount = bugCount,
                LastLaunchUtc = pointer?.LastLaunchUtc,
                LastLaunchMode = pointer?.LastLaunchMode,
                LastExitCode = pointer?.LastExitCode,
                Manifest = manifest,
                Metadata = manifest.Metadata ?? LoadGameMetadata(gameId),
                CoverImagePath = GetArtworkPath(gameId, "cover"),
                HeroImagePath = GetArtworkPath(gameId, "hero")
            });
        }

        return results.OrderBy(g => g.GameTitle, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public void SaveGameMetadata(string gameId, GameMetadataPayload metadata)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(MetadataDir);
            string path = Path.Combine(MetadataDir, $"{SyncPathHelper.SanitizeSegment(gameId)}.json");
            File.WriteAllText(path, JsonSerializer.Serialize(metadata, GolemSyncDefaults.JsonOptions));
        }
    }

    public GameMetadataPayload? LoadGameMetadata(string gameId)
    {
        string path = Path.Combine(MetadataDir, $"{SyncPathHelper.SanitizeSegment(gameId)}.json");
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<GameMetadataPayload>(File.ReadAllText(path), GolemSyncDefaults.JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public string SaveArtwork(string gameId, string kind, string ext, byte[] bytes, string? sourceUrl = null)
    {
        string safeKind = kind.Equals("hero", StringComparison.OrdinalIgnoreCase) ? "hero" : "cover";
        string safeExt = string.IsNullOrWhiteSpace(ext) ? ".png" : (ext.StartsWith('.') ? ext.ToLowerInvariant() : "." + ext.ToLowerInvariant());
        string dir = Path.Combine(ArtworkDir, SyncPathHelper.SanitizeSegment(gameId));
        Directory.CreateDirectory(dir);
        foreach (string old in Directory.EnumerateFiles(dir, $"{safeKind}.*"))
        {
            try { File.Delete(old); } catch { }
        }
        string dest = Path.Combine(dir, $"{safeKind}{safeExt}");
        File.WriteAllBytes(dest, bytes);
        string sourcePath = Path.Combine(dir, $"{safeKind}_source.txt");
        if (string.IsNullOrWhiteSpace(sourceUrl))
        {
            try { if (File.Exists(sourcePath)) File.Delete(sourcePath); } catch { }
        }
        else
        {
            File.WriteAllText(sourcePath, sourceUrl.Trim());
        }
        return dest;
    }

    public string? GetArtworkPath(string gameId, string kind)
    {
        string safeKind = kind.Equals("hero", StringComparison.OrdinalIgnoreCase) ? "hero" : "cover";
        string dir = Path.Combine(ArtworkDir, SyncPathHelper.SanitizeSegment(gameId));
        if (!Directory.Exists(dir)) return null;
        return Directory.EnumerateFiles(dir, $"{safeKind}.*").FirstOrDefault();
    }

    public string? GetArtworkSourceUrl(string gameId, string kind)
    {
        string safeKind = kind.Equals("hero", StringComparison.OrdinalIgnoreCase) ? "hero" : "cover";
        string sourcePath = Path.Combine(ArtworkDir, SyncPathHelper.SanitizeSegment(gameId), $"{safeKind}_source.txt");
        if (!File.Exists(sourcePath)) return null;
        try
        {
            string txt = File.ReadAllText(sourcePath).Trim();
            return string.IsNullOrWhiteSpace(txt) ? null : txt;
        }
        catch
        {
            return null;
        }
    }

    public GameControlsConfig LoadOrCreateControls(
        string gameId,
        string platform,
        string? gameTitle = null,
        IReadOnlyList<ControlBindingEntry>? manifestDefaults = null)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(ControlsDir);
            string safeId = SyncPathHelper.SanitizeSegment(gameId);
            string titleOrId = !string.IsNullOrWhiteSpace(gameTitle) ? gameTitle : safeId;
            string path = Path.Combine(ControlsDir, $"{safeId}.json");
            if (File.Exists(path))
            {
                try
                {
                    var loaded = JsonSerializer.Deserialize<GameControlsConfig>(File.ReadAllText(path), GolemSyncDefaults.JsonOptions);
                    if (loaded is not null)
                    {
                        loaded.GameId = titleOrId;
                        if (string.IsNullOrWhiteSpace(loaded.Platform)) loaded.Platform = platform;
                        PortControlsTranslator.NormalizeSorted(loaded, manifestDefaults);
                        loaded.GameId = safeId;
                        return loaded;
                    }
                }
                catch
                {
                }
            }

            GameControlsConfig fresh = PortControlsTranslator.BuildDefaultConfig(titleOrId, platform, manifestDefaults);
            fresh.GameId = safeId;
            File.WriteAllText(path, JsonSerializer.Serialize(fresh, GolemSyncDefaults.JsonOptions));
            return fresh;
        }
    }

    public void SyncCorePortControls(string gameId, string platform, IReadOnlyList<ControlBindingEntry> coreControls)
    {
        if (coreControls is not { Count: > 0 }) return;
        lock (_gate)
        {
            Directory.CreateDirectory(ControlsDir);
            string safeId = SyncPathHelper.SanitizeSegment(gameId);
            var cfg = new GameControlsConfig
            {
                GameId = safeId,
                Platform = (platform ?? "").Trim().ToLowerInvariant(),
                Customized = false,
                UpdatedUtc = DateTime.UtcNow.ToString("O"),
                Bindings = coreControls.Select(b => new ControlBindingEntry
                {
                    ActionId = b.ActionId,
                    DisplayName = b.DisplayName,
                    Description = b.Description,
                    KbmBinding = string.IsNullOrWhiteSpace(b.KbmBinding) ? "Unbound" : b.KbmBinding,
                    ControllerBinding = string.IsNullOrWhiteSpace(b.ControllerBinding) ? "Unbound" : b.ControllerBinding,
                    DefaultKbm = string.IsNullOrWhiteSpace(b.KbmBinding) ? "Unbound" : b.KbmBinding,
                    DefaultController = string.IsNullOrWhiteSpace(b.ControllerBinding) ? "Unbound" : b.ControllerBinding
                }).ToList()
            };
            string path = Path.Combine(ControlsDir, $"{safeId}.json");
            File.WriteAllText(path, JsonSerializer.Serialize(cfg, GolemSyncDefaults.JsonOptions));
            PortControlsTranslator.ApplyControlsToSettingsJson(GetGameSettingsFile(safeId), cfg);
        }
    }

    public void SaveControls(GameControlsConfig config)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(ControlsDir);
            string safeId = SyncPathHelper.SanitizeSegment(config.GameId);
            config.GameId = safeId;
            config.UpdatedUtc = DateTime.UtcNow.ToString("O");
            PortControlsTranslator.NormalizeSorted(config);
            string path = Path.Combine(ControlsDir, $"{safeId}.json");
            File.WriteAllText(path, JsonSerializer.Serialize(config, GolemSyncDefaults.JsonOptions));
            PortControlsTranslator.ApplyControlsToSettingsJson(GetGameSettingsFile(safeId), config);
        }
    }

    public void MarkAllCurrentSavesOrigin(string gameId, string origin)
    {
        lock (_gate)
        {
            string memcardDir = GetGameMemcardDir(gameId);
            SaveOriginStore store = LoadSaveOriginsLocked(gameId);
            string now = DateTime.UtcNow.ToString("O");

            var liveRels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in Directory.EnumerateFiles(memcardDir, "*", SearchOption.AllDirectories))
            {
                string rel = SyncPathHelper.NormalizeForwardSlashes(Path.GetRelativePath(memcardDir, file));
                liveRels.Add(rel);
                var fi = new FileInfo(file);
                string sha = SyncPathHelper.ComputeSha256(file);
                store.Files[rel] = new SaveOriginEntry
                {
                    RelativePath = rel,
                    Origin = origin,
                    Sha256 = sha,
                    SizeBytes = fi.Length,
                    LastWriteUtc = fi.LastWriteTimeUtc,
                    RecordedUtc = now
                };
            }

            foreach (string stale in store.Files.Keys.Where(k => !liveRels.Contains(k)).ToList())
            {
                store.Files.Remove(stale);
            }

            SaveSaveOriginsLocked(gameId, store);
        }
        RefreshSaveRevision(gameId, "Golem");
    }

    public void ScanAndMarkLocalPlaySaves(string gameId)
    {
        lock (_gate)
        {
            string memcardDir = GetGameMemcardDir(gameId);
            SaveOriginStore store = LoadSaveOriginsLocked(gameId);
            string now = DateTime.UtcNow.ToString("O");

            var liveRels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in Directory.EnumerateFiles(memcardDir, "*", SearchOption.AllDirectories))
            {
                string rel = SyncPathHelper.NormalizeForwardSlashes(Path.GetRelativePath(memcardDir, file));
                liveRels.Add(rel);
                var fi = new FileInfo(file);
                string sha = SyncPathHelper.ComputeSha256(file);
                if (!store.Files.TryGetValue(rel, out SaveOriginEntry? existing)
                    || !string.Equals(existing.Sha256, sha, StringComparison.OrdinalIgnoreCase))
                {
                    store.Files[rel] = new SaveOriginEntry
                    {
                        RelativePath = rel,
                        Origin = "Golem",
                        Sha256 = sha,
                        SizeBytes = fi.Length,
                        LastWriteUtc = fi.LastWriteTimeUtc,
                        RecordedUtc = now
                    };
                }
            }

            foreach (string stale in store.Files.Keys.Where(k => !liveRels.Contains(k)).ToList())
            {
                store.Files.Remove(stale);
            }

            SaveSaveOriginsLocked(gameId, store);
        }
        RefreshSaveRevision(gameId, "Golem");
    }

    public List<SaveFileViewItem> GetSaveEntriesWithOrigin(string gameId)
    {
        lock (_gate)
        {
            string memcardDir = GetGameMemcardDir(gameId);
            SaveOriginStore store = LoadSaveOriginsLocked(gameId);
            var list = new List<SaveFileViewItem>();
            if (!Directory.Exists(memcardDir)) return list;

            foreach (string file in Directory.EnumerateFiles(memcardDir, "*", SearchOption.AllDirectories))
            {
                string rel = SyncPathHelper.NormalizeForwardSlashes(Path.GetRelativePath(memcardDir, file));
                var fi = new FileInfo(file);
                string origin = store.Files.TryGetValue(rel, out SaveOriginEntry? entry) && !string.IsNullOrWhiteSpace(entry.Origin)
                    ? NormalizeSaveOrigin(entry.Origin)
                    : "Golem";
                list.Add(new SaveFileViewItem
                {
                    RelativePath = rel,
                    SizeBytes = fi.Length,
                    LastWriteUtc = fi.LastWriteTimeUtc,
                    Origin = origin
                });
            }

            return list.OrderByDescending(f => f.LastWriteUtc).ThenBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    private static string NormalizeSaveOrigin(string origin)
    {
        string trimmed = origin.Trim();
        if (string.Equals(trimmed, "Golem Play", StringComparison.OrdinalIgnoreCase)) return "Golem";
        if (string.Equals(trimmed, "Golem Build", StringComparison.OrdinalIgnoreCase)) return "Kiln";
        return trimmed;
    }

    private string GetSaveOriginPath(string gameId)
        => Path.Combine(SettingsDir, SyncPathHelper.SanitizeSegment(gameId), "save_origin.json");

    public string GetSaveRevisionPath(string gameId)
        => Path.Combine(SettingsDir, SyncPathHelper.SanitizeSegment(gameId), "save_revision.json");

    public SaveRevisionState RefreshSaveRevision(string gameId, string localOrigin = "Golem")
    {
        string safeId = SyncPathHelper.SanitizeSegment(gameId);
        return SaveRevisionTracker.RefreshAndGetState(GetGameMemcardDir(safeId), GetSaveRevisionPath(safeId), safeId, localOrigin);
    }

    public SaveRevisionState RecordSyncedSaveRevision(string gameId, int syncedRevision, string origin)
    {
        string safeId = SyncPathHelper.SanitizeSegment(gameId);
        return SaveRevisionTracker.RecordSyncedState(GetGameMemcardDir(safeId), GetSaveRevisionPath(safeId), safeId, syncedRevision, origin);
    }

    private SaveOriginStore LoadSaveOriginsLocked(string gameId)
    {
        string path = GetSaveOriginPath(gameId);
        if (File.Exists(path))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<SaveOriginStore>(File.ReadAllText(path), GolemSyncDefaults.JsonOptions);
                if (loaded is not null)
                {
                    loaded.Files ??= new Dictionary<string, SaveOriginEntry>(StringComparer.OrdinalIgnoreCase);
                    return loaded;
                }
            }
            catch
            {
            }
        }
        return new SaveOriginStore { GameId = SyncPathHelper.SanitizeSegment(gameId) };
    }

    private void SaveSaveOriginsLocked(string gameId, SaveOriginStore store)
    {
        string path = GetSaveOriginPath(gameId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(store, GolemSyncDefaults.JsonOptions));
    }

    public void SetActiveVersion(string gameId, string version)
    {
        string gameDir = Path.Combine(ReleasesDir, SyncPathHelper.SanitizeSegment(gameId));
        if (!Directory.Exists(gameDir)) return;
        string verDir = Path.Combine(gameDir, SyncPathHelper.SanitizeSegment(version));
        if (!Directory.Exists(verDir)) return;

        SaveActivePointer(gameDir, new ActiveReleasePointer
        {
            GameId = gameId,
            ActiveVersion = version
        }, preserveLaunchStats: true);
    }

    public List<InstalledVersionRecord> GetGameVersionHistory(string gameId)
    {
        var results = new List<InstalledVersionRecord>();
        if (string.IsNullOrWhiteSpace(gameId)) return results;

        string safeId = SyncPathHelper.SanitizeSegment(gameId);
        string gameDir = Path.Combine(ReleasesDir, safeId);
        if (!Directory.Exists(gameDir)) return results;

        ActiveReleasePointer? pointer = LoadActivePointer(gameDir);
        string? activeVer = pointer?.ActiveVersion;

        foreach (string verDir in Directory.EnumerateDirectories(gameDir))
        {
            string dirName = Path.GetFileName(verDir);
            if (string.IsNullOrWhiteSpace(dirName) || dirName.StartsWith('.')) continue;

            string manifestPath = Path.Combine(verDir, "manifest.json");
            ReleaseManifest? manifest = null;
            if (File.Exists(manifestPath))
            {
                try
                {
                    manifest = JsonSerializer.Deserialize<ReleaseManifest>(
                        File.ReadAllText(manifestPath),
                        GolemSyncDefaults.JsonOptions);
                }
                catch
                {
                }
            }

            string version = !string.IsNullOrWhiteSpace(manifest?.Version) ? manifest!.Version : dirName;
            string portVersion = !string.IsNullOrWhiteSpace(manifest?.PortVersion)
                ? PortVersionService.Normalize(manifest!.PortVersion)
                : (!string.IsNullOrWhiteSpace(version) && !version.StartsWith("rc-", StringComparison.OrdinalIgnoreCase)
                    ? PortVersionService.Normalize(version)
                    : version);
            string createdAt = manifest?.CreatedAtUtc ?? "";
            if (string.IsNullOrWhiteSpace(createdAt))
            {
                try { createdAt = Directory.GetCreationTimeUtc(verDir).ToString("O"); } catch { }
            }

            bool isActive = !string.IsNullOrWhiteSpace(activeVer)
                && string.Equals(dirName, activeVer, StringComparison.OrdinalIgnoreCase);

            results.Add(new InstalledVersionRecord
            {
                Version = version,
                PortVersion = portVersion,
                VersionNotes = manifest?.VersionNotes,
                CreatedAtUtc = createdAt,
                SourceDevice = manifest?.SourceDevice ?? "",
                IsActive = isActive,
                IsDelta = manifest?.IsDelta == true,
                BaseVersion = manifest?.BaseVersion
            });
        }

        if (results.Count > 0 && !results.Any(r => r.IsActive))
        {
            results.Sort((a, b) =>
            {
                int cmp = PortVersionService.CompareVersions(b.PortVersion, a.PortVersion);
                if (cmp != 0) return cmp;
                return string.Compare(b.CreatedAtUtc, a.CreatedAtUtc, StringComparison.OrdinalIgnoreCase);
            });
            results[0].IsActive = true;
            return results;
        }

        results.Sort((a, b) =>
        {
            int cmp = PortVersionService.CompareVersions(b.PortVersion, a.PortVersion);
            if (cmp != 0) return cmp;
            return string.Compare(b.CreatedAtUtc, a.CreatedAtUtc, StringComparison.OrdinalIgnoreCase);
        });
        return results;
    }

    public DeleteGameResult DeleteGame(string gameId, bool keepSaves)
    {
        if (string.IsNullOrWhiteSpace(gameId))
        {
            return new DeleteGameResult { Success = false, SavesKept = keepSaves, Error = "Invalid game ID." };
        }

        lock (_gate)
        {
            try
            {
                string safeId = SyncPathHelper.SanitizeSegment(gameId);

                // Delete the game release directory first — this is required for removal to succeed.
                DeleteDirectorySafe(Path.Combine(ReleasesDir, safeId));

                // Secondary cleanup is best-effort so a lingering log handle or Wine symlink never causes a false failure.
                try { DeleteDirectorySafe(Path.Combine(ProtonPrefixDir, safeId)); } catch { }
                try { DeleteDirectorySafe(Path.Combine(LogsDir, safeId)); } catch { }
                try { DeleteDirectorySafe(Path.Combine(BugBundlesDir, safeId)); } catch { }
                try { DeleteFileSafe(Path.Combine(ControlsDir, $"{safeId}.json")); } catch { }
                try { DeleteFileSafe(Path.Combine(MetadataDir, $"{safeId}.json")); } catch { }

                string settingsGameDir = Path.Combine(SettingsDir, safeId);
                if (keepSaves)
                {
                    // Preserve save_origin.json & save_revision.json plus all Saves/SavesStaging/SavesBackup folders.
                    try { DeleteFileSafe(Path.Combine(settingsGameDir, "settings.json")); } catch { }
                }
                else
                {
                    try { DeleteDirectorySafe(Path.Combine(SavesDir, safeId)); } catch { }
                    try { DeleteDirectorySafe(Path.Combine(SavesStagingDir, safeId)); } catch { }
                    try { DeleteDirectorySafe(Path.Combine(SavesBackupDir, safeId)); } catch { }
                    try { DeleteDirectorySafe(settingsGameDir); } catch { }
                }

                if (Settings.PreferProtonByGame is not null)
                {
                    bool removedPref = Settings.PreferProtonByGame.Remove(safeId);
                    if (!string.Equals(safeId, gameId, StringComparison.OrdinalIgnoreCase))
                    {
                        removedPref |= Settings.PreferProtonByGame.Remove(gameId);
                    }
                    if (removedPref)
                    {
                        SaveSettings(Settings);
                    }
                }

                return new DeleteGameResult
                {
                    Success = true,
                    SavesKept = keepSaves
                };
            }
            catch (Exception ex)
            {
                return new DeleteGameResult
                {
                    Success = false,
                    SavesKept = keepSaves,
                    Error = ex.Message
                };
            }
        }
    }

    private static void DeleteFileSafe(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            FileAttributes attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
            }
        }
        catch
        {
        }
        File.Delete(path);
    }

    private static bool IsSymlinkOrReparsePoint(string path)
    {
        try
        {
            FileAttributes attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }
        }
        catch
        {
        }

        try
        {
            if (new FileInfo(path).LinkTarget is not null)
            {
                return true;
            }
        }
        catch
        {
        }

        try
        {
            if (new DirectoryInfo(path).LinkTarget is not null)
            {
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    private static void UnlinkSymlinkSafe(string path)
    {
        try { File.Delete(path); return; } catch { }
        try { Directory.Delete(path, recursive: false); } catch { }
    }

    internal static void DeleteDirectorySafe(string dir)
    {
        if (!Directory.Exists(dir) && !File.Exists(dir)) return;

        // If the root itself is a symlink/reparse point, unlink only the link itself.
        if (IsSymlinkOrReparsePoint(dir))
        {
            UnlinkSymlinkSafe(dir);
            return;
        }

        var stack = new Stack<string>();
        stack.Push(dir);

        while (stack.Count > 0)
        {
            string current = stack.Pop();
            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(current, "*", SearchOption.TopDirectoryOnly).ToList();
            }
            catch
            {
                continue;
            }

            foreach (string entry in entries)
            {
                if (IsSymlinkOrReparsePoint(entry))
                {
                    // NEVER traverse Wine/Proton symlinks (e.g., dosdevices/z: -> /). Unlink the link itself only.
                    UnlinkSymlinkSafe(entry);
                    continue;
                }

                try
                {
                    FileAttributes attrs = File.GetAttributes(entry);
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                    {
                        File.SetAttributes(entry, attrs & ~FileAttributes.ReadOnly);
                    }
                    if ((attrs & FileAttributes.Directory) != 0)
                    {
                        stack.Push(entry);
                    }
                }
                catch
                {
                }
            }
        }

        Directory.Delete(dir, recursive: true);
    }

    public void RecordLaunchOutcome(string gameId, string launchMode, int exitCode)
    {
        string gameDir = Path.Combine(ReleasesDir, SyncPathHelper.SanitizeSegment(gameId));
        if (!Directory.Exists(gameDir)) return;

        ActiveReleasePointer ptr = LoadActivePointer(gameDir) ?? new ActiveReleasePointer { GameId = gameId };
        ptr.LastLaunchUtc = DateTime.UtcNow.ToString("O");
        ptr.LastLaunchMode = launchMode;
        ptr.LastExitCode = exitCode;
        SaveActivePointer(gameDir, ptr, preserveLaunchStats: false);
    }

    private ActiveReleasePointer? LoadActivePointer(string gameDir)
    {
        string path = Path.Combine(gameDir, "active.json");
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<ActiveReleasePointer>(File.ReadAllText(path), GolemSyncDefaults.JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private void SaveActivePointer(string gameDir, ActiveReleasePointer pointer, bool preserveLaunchStats)
    {
        string path = Path.Combine(gameDir, "active.json");
        if (preserveLaunchStats)
        {
            ActiveReleasePointer? existing = LoadActivePointer(gameDir);
            if (existing is not null)
            {
                pointer.LastLaunchUtc ??= existing.LastLaunchUtc;
                pointer.LastLaunchMode ??= existing.LastLaunchMode;
                pointer.LastExitCode ??= existing.LastExitCode;
            }
        }
        string tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(pointer, GolemSyncDefaults.JsonOptions));
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    private static void EnsureUnixExecutablePermissions(string releaseDir, ReleaseManifest manifest)
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            if (!string.IsNullOrWhiteSpace(manifest.LinuxRelativeExe))
            {
                string exe = SyncPathHelper.GetSafeSubPath(releaseDir, manifest.LinuxRelativeExe);
                if (File.Exists(exe))
                {
                    File.SetUnixFileMode(exe,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                        UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                }
            }
        }
        catch
        {
        }
    }

    private List<RomVaultEntry> LoadRomsIndex()
    {
        if (!File.Exists(RomsIndexPath)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<RomVaultEntry>>(File.ReadAllText(RomsIndexPath), GolemSyncDefaults.JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private void SaveRomsIndex(List<RomVaultEntry> entries)
    {
        Directory.CreateDirectory(RomsDir);
        File.WriteAllText(RomsIndexPath, JsonSerializer.Serialize(entries, GolemSyncDefaults.JsonOptions));
    }
}
