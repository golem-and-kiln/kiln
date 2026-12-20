using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Golem.Sync;

public static class GolemSyncDefaults
{
    public const string MulticastAddress = "224.0.0.167";
    public const int DiscoveryPort = 53317;
    public const int DefaultPlayPort = 53318;
    public const int DefaultBuildPort = 53319;
    public const string ProtocolId = "golem-sync-v1";

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

public sealed class PeerAnnouncement
{
    public string Protocol { get; set; } = GolemSyncDefaults.ProtocolId;
    public string PeerId { get; set; } = "";
    public string Alias { get; set; } = "";
    public string Role { get; set; } = "play"; // "play" or "build"
    public string Platform { get; set; } = "";
    public string HostIp { get; set; } = "";
    public int HttpPort { get; set; } = GolemSyncDefaults.DefaultPlayPort;
    public bool DeveloperMode { get; set; }
    public bool RequiresPin { get; set; }
    public bool AwaitingPair { get; set; }
    public long FreeSpaceBytes { get; set; }
    public bool Announce { get; set; }
    public string Transport { get; set; } = "lan"; // "lan" or "wired"
    public string PrimaryPlayPeerId { get; set; } = "";
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;

    [JsonIgnore]
    public bool IsDirectWired => string.Equals(Transport, "wired", StringComparison.OrdinalIgnoreCase)
        || LanDiscoveryService.IsLinkLocalIpv4(HostIp);
}

public sealed class ReleaseManifest
{
    public string GameId { get; set; } = "";
    public string GameTitle { get; set; } = "";
    public string Platform { get; set; } = "";
    public string Version { get; set; } = "";
    public string PortVersion { get; set; } = "";
    public string? VersionNotes { get; set; }
    public string BinaryHash { get; set; } = "";
    public string CreatedAtUtc { get; set; } = "";
    public string SourceDevice { get; set; } = "";
    public string? LinuxRelativeExe { get; set; }
    public string? WindowsRelativeExe { get; set; }
    public string? RomFileName { get; set; }
    public string? RomSha256 { get; set; }
    public long RomSizeBytes { get; set; }
    public string RomArgFlag { get; set; } = "--rom";
    public string? MemcardArgFlag { get; set; }
    public string? WorkingDirectoryRel { get; set; }
    public List<string> ModFolders { get; set; } = [];
    public List<string> ExtraArgs { get; set; } = [];
    public List<ControlBindingEntry>? DefaultControls { get; set; }
    public GameMetadataPayload? Metadata { get; set; }
    public bool IsDelta { get; set; }
    public string? BaseVersion { get; set; }
    public List<string>? DeletedFiles { get; set; }
    public int TotalFileCount { get; set; }
    public int ChangedFileCount { get; set; }
}

public sealed class ReleaseFileEntry
{
    public string Path { get; set; } = "";
    public long SizeBytes { get; set; }
    public string Sha256 { get; set; } = "";
}

public sealed class ReleaseFileIndex
{
    public string GameId { get; set; } = "";
    public string Version { get; set; } = "";
    public string? PortVersion { get; set; }
    public string GeneratedAtUtc { get; set; } = "";
    public List<ReleaseFileEntry> Files { get; set; } = [];
}

public sealed class GameMetadataPayload
{
    public string? DisplayTitle { get; set; }
    public string? PlatformLabel { get; set; }
    public string? ReleaseDate { get; set; }
    public string? ReleaseYear { get; set; }
    public string? Developer { get; set; }
    public string? Publisher { get; set; }
    public string? Genre { get; set; }
    public string? Summary { get; set; }
    public string? Notes { get; set; }
    public string? WikipediaUrl { get; set; }
    public string? LibretroSystem { get; set; }
    public string? LibretroName { get; set; }
    public string? WikipediaSlug { get; set; }
    public int? SteamGridDbGameId { get; set; }
    public string? CoverUrl { get; set; }
    public string? HeroUrl { get; set; }
}

public sealed class CatalogMetadataManifest
{
    public int SchemaVersion { get; set; } = 1;
    public string GameId { get; set; } = "";
    public string GameKey { get; set; } = "";
    public string DisplayTitle { get; set; } = "";
    public string Platform { get; set; } = "";
    public string? PlatformLabel { get; set; }
    public string? ReleaseDate { get; set; }
    public string? ReleaseYear { get; set; }
    public string? Developer { get; set; }
    public string? Publisher { get; set; }
    public string? Genre { get; set; }
    public string? Summary { get; set; }
    public string? LibretroSystem { get; set; }
    public string? LibretroName { get; set; }
    public string? WikipediaSlug { get; set; }
    public int? SteamGridDbGameId { get; set; }
    public string? CoverUrl { get; set; }
    public string? HeroUrl { get; set; }
    public bool? IsFinished { get; set; }
    public bool? IsPlayable { get; set; }
    public string? PcSourceFormat { get; set; } // "iso" | "folder" | "both" (PC games only)
}

public sealed class CatalogGameItem
{
    public string GameId { get; set; } = "";
    public string GameKey { get; set; } = "";
    public string Title { get; set; } = "";
    public string DisplayTitle { get; set; } = "";
    public string Platform { get; set; } = "";
    public string PortVersion { get; set; } = PortVersionService.DefaultVersion;
    public string? PortVersionNotes { get; set; }
    public string PortBinaryHash { get; set; } = "";
    public int SaveRevision { get; set; }
    public string SaveCompositeSha256 { get; set; } = "";
    public bool IsNativePc { get; set; }
    public bool HasLinuxBinary { get; set; }
    public bool HasWindowsBinary { get; set; }
    public bool HasRom { get; set; }
    public string? RomFileName { get; set; }
    public long RomSizeBytes { get; set; }
    public string? RomSha256 { get; set; }
    public List<string> ModFolders { get; set; } = [];
    public bool HasCoverArt { get; set; }
    public bool HasHeroArt { get; set; }
    public GameMetadataPayload? Metadata { get; set; }

    public string SourceKind { get; set; } = "LAN"; // "GitHub" or "LAN"
    public string? GitHubRepoFullName { get; set; }
    public string? GitHubRepoUrl { get; set; }
    public bool IsPrivateRepo { get; set; }
    public string? ReleaseDownloadApiUrl { get; set; }
    public string? ReleaseAssetName { get; set; }
    public long ReleaseAssetSizeBytes { get; set; }
    public string? ReleaseTag { get; set; }
    public bool IsFinished { get; set; }
    public bool IsPlayable { get; set; }
}

public sealed class ControlBindingEntry
{
    public string ActionId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string? Description { get; set; }
    public string KbmBinding { get; set; } = "Unbound";
    public string ControllerBinding { get; set; } = "Unbound";
    public string DefaultKbm { get; set; } = "Unbound";
    public string DefaultController { get; set; } = "Unbound";
}

public sealed class GameControlsConfig
{
    public string GameId { get; set; } = "";
    public string Platform { get; set; } = "";
    public bool Customized { get; set; }
    public List<ControlBindingEntry> Bindings { get; set; } = [];
    public string UpdatedUtc { get; set; } = "";
}

public sealed class SaveOriginEntry
{
    public string RelativePath { get; set; } = "";
    public string Origin { get; set; } = "Unknown"; // "Kiln" or "Golem"
    public string Sha256 { get; set; } = "";
    public long SizeBytes { get; set; }
    public DateTime LastWriteUtc { get; set; }
    public string RecordedUtc { get; set; } = "";
}

public sealed class SaveOriginStore
{
    public string GameId { get; set; } = "";
    public Dictionary<string, SaveOriginEntry> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class SaveFileViewItem
{
    public string RelativePath { get; set; } = "";
    public long SizeBytes { get; set; }
    public DateTime LastWriteUtc { get; set; }
    public string Origin { get; set; } = "Unknown";
}

public sealed class InstalledGameState
{
    public string GameId { get; set; } = "";
    public string GameTitle { get; set; } = "";
    public string Platform { get; set; } = "";
    public string ActiveVersion { get; set; } = "";
    public string PortVersion { get; set; } = "";
    public string BinaryHash { get; set; } = "";
    public int SaveRevision { get; set; }
    public int SaveLastSyncedRevision { get; set; }
    public string SaveCompositeSha256 { get; set; } = "";
    public List<string> InstalledVersions { get; set; } = [];
    public string ActiveReleaseDir { get; set; } = "";
    public bool HasLinuxBinary { get; set; }
    public bool HasWindowsBinary { get; set; }
    public string? LinuxRelativeExe { get; set; }
    public string? WindowsRelativeExe { get; set; }
    public string? RomFileName { get; set; }
    public string? RomSha256 { get; set; }
    public bool HasRom { get; set; }
    public string? ResolvedRomPath { get; set; }
    public int ModCount { get; set; }
    public List<string> ModFolders { get; set; } = [];
    public int PendingConflictCount { get; set; }
    public int PendingBugReportCount { get; set; }
    public string? LastLaunchUtc { get; set; }
    public string? LastLaunchMode { get; set; }
    public int? LastExitCode { get; set; }
    public ReleaseManifest? Manifest { get; set; }
    public GameMetadataPayload? Metadata { get; set; }
    public string? CoverImagePath { get; set; }
    public string? HeroImagePath { get; set; }
}

public sealed class InstalledVersionRecord
{
    public string Version { get; set; } = "";
    public string PortVersion { get; set; } = "";
    public string? VersionNotes { get; set; }
    public string CreatedAtUtc { get; set; } = "";
    public string SourceDevice { get; set; } = "";
    public bool IsActive { get; set; }
    public bool IsDelta { get; set; }
    public string? BaseVersion { get; set; }
}

public sealed class DeleteGameResult
{
    public bool Success { get; set; }
    public bool SavesKept { get; set; }
    public string? Error { get; set; }
}

public sealed class RomCheckRequest
{
    public string GameId { get; set; } = "";
    public string Platform { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long SizeBytes { get; set; }
}

public sealed class RomCheckResponse
{
    public bool Exists { get; set; }
    public string? StoredPath { get; set; }
    public string? Sha256 { get; set; }
}

public sealed class RomVaultEntry
{
    public string GameId { get; set; } = "";
    public string Platform { get; set; } = "";
    public string FileName { get; set; } = "";
    public string RelativePath { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long SizeBytes { get; set; }
    public string AddedAtUtc { get; set; } = "";
}

public sealed class SaveFileEntry
{
    public string RelativePath { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long SizeBytes { get; set; }
    public DateTime LastWriteUtc { get; set; }
}

public sealed class SaveManifest
{
    public string GameId { get; set; } = "";
    public string GameTitle { get; set; } = "";
    public string Platform { get; set; } = "";
    public string SourceDevice { get; set; } = "";
    public int SaveRevision { get; set; }
    public int BaseRevision { get; set; }
    public string BaseCompositeSha256 { get; set; } = "";
    public string CompositeSha256 { get; set; } = "";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public List<SaveFileEntry> Files { get; set; } = [];
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SaveSyncStatus
{
    Identical,
    AutoPromoted,
    ConflictHeld
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SaveConflictResolution
{
    KeepLocal,
    UseIncoming,
    KeepBoth
}

public sealed class SaveFileDiff
{
    public string RelativePath { get; set; } = "";
    public string Reason { get; set; } = "";
    public DateTime? LocalWriteUtc { get; set; }
    public DateTime? IncomingWriteUtc { get; set; }
    public long LocalSize { get; set; }
    public long IncomingSize { get; set; }
}

public sealed class SaveConflictRecord
{
    public string ConflictId { get; set; } = "";
    public string StagingDir { get; set; } = "";
    public string GameId { get; set; } = "";
    public string GameTitle { get; set; } = "";
    public string Platform { get; set; } = "";
    public string SourceDevice { get; set; } = "";
    public string ReceivedUtc { get; set; } = "";
    public string Summary { get; set; } = "";
    public List<SaveFileDiff> Diffs { get; set; } = [];
}

public sealed class SaveSyncResponse
{
    public SaveSyncStatus Status { get; set; }
    public string GameId { get; set; } = "";
    public string Message { get; set; } = "";
    public int FilesUpdated { get; set; }
    public int EffectiveRevision { get; set; }
    public string? BackupDir { get; set; }
    public SaveConflictRecord? Conflict { get; set; }
}

public sealed class BugBundleUploadResult
{
    public bool Accepted { get; set; }
    public string GameId { get; set; } = "";
    public string GameTitle { get; set; } = "";
    public string SavedPath { get; set; } = "";
    public string Message { get; set; } = "";
}

public sealed class CatalogPushEnvelope
{
    public string SourceAlias { get; set; } = "";
    public string SourceHost { get; set; } = "";
    public int SourcePort { get; set; } = GolemSyncDefaults.DefaultBuildPort;
    public string SourceTransport { get; set; } = "lan"; // "lan" or "wired"
    public bool IsPrimaryDevice { get; set; }
    public PlayUpdateManifest? AppUpdateManifest { get; set; }
    public List<CatalogGameItem> Items { get; set; } = [];

    [JsonIgnore]
    public bool IsDirectWired => string.Equals(SourceTransport, "wired", StringComparison.OrdinalIgnoreCase)
        || LanDiscoveryService.IsLinkLocalIpv4(SourceHost);
}

public sealed class HandheldPendingRequest
{
    public string RequestId { get; set; } = "";
    public string Kind { get; set; } = ""; // "refresh_catalog", "install_game", "install_app_update", "pull_saves", "push_saves", "push_bug_bundle", "pair_confirm"
    public string GameId { get; set; } = "";
    public string GameTitle { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Pin { get; set; } = "";
    public string PeerId { get; set; } = "";
    public string PeerAlias { get; set; } = "";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public sealed class PairedPeerRecord
{
    public string PeerId { get; set; } = "";
    public string Alias { get; set; } = "";
    public string AuthToken { get; set; } = "";
    public string PairedAtUtc { get; set; } = "";
    public string LastIp { get; set; } = "";
    public int LastPort { get; set; } = GolemSyncDefaults.DefaultPlayPort;
    public bool IsPrimary { get; set; }
}

public sealed class PairConfirmRequest
{
    public string PeerId { get; set; } = "";
    public string Alias { get; set; } = "";
    public string Pin { get; set; } = "";
    public string HostIp { get; set; } = "";
    public int HttpPort { get; set; } = GolemSyncDefaults.DefaultPlayPort;
}

public sealed class PairConfirmResponse
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public string BuildPeerId { get; set; } = "";
    public string BuildAlias { get; set; } = "";
    public string BuildHost { get; set; } = "";
    public int BuildPort { get; set; } = GolemSyncDefaults.DefaultBuildPort;
    public string AuthToken { get; set; } = "";
}

public sealed class DeviceLinkRequest
{
    public string Pin { get; set; } = "";
    public string BuildPeerId { get; set; } = "";
    public string BuildAlias { get; set; } = "";
    public string BuildHost { get; set; } = "";
    public int BuildPort { get; set; } = GolemSyncDefaults.DefaultBuildPort;
    public string AuthToken { get; set; } = "";
    public string AssignedDeviceName { get; set; } = "";
}

public sealed class DeviceLinkResponse
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public string DevicePeerId { get; set; } = "";
    public string DeviceAlias { get; set; } = "";
    public string DeviceHost { get; set; } = "";
    public int DevicePort { get; set; } = GolemSyncDefaults.DefaultPlayPort;
}

public sealed class HandheldTransferStatusUpdate
{
    public string RequestId { get; set; } = "";
    public string GameId { get; set; } = "";
    public string Phase { get; set; } = ""; // "working", "completed", "failed"
    public string Message { get; set; } = "";
    public double Percentage { get; set; }
}

public sealed class TransferProgress
{
    public string Operation { get; set; } = "";
    public string FileName { get; set; } = "";
    public long BytesTransferred { get; set; }
    public long TotalBytes { get; set; }
    public double Percentage => TotalBytes > 0 ? Math.Clamp(BytesTransferred * 100.0 / TotalBytes, 0.0, 100.0) : 0.0;
}

public sealed class PlayUpdateManifest
{
    public string Version { get; set; } = "";
    public string BuildId { get; set; } = "";
    public string BuildUtc { get; set; } = "";
    public string Tag { get; set; } = "";
    public string LinuxAssetName { get; set; } = "";
    public string LinuxSha256 { get; set; } = "";
    public long LinuxSizeBytes { get; set; }
    public string WindowsAssetName { get; set; } = "";
    public string WindowsSha256 { get; set; } = "";
    public long WindowsSizeBytes { get; set; }
    public string Notes { get; set; } = "";
}

public sealed class LocalBuildInfo
{
    public string Version { get; set; } = "";
    public string BuildId { get; set; } = "";
    public string BuildUtc { get; set; } = "";
    public string Tag { get; set; } = "";
}

public sealed class UpdateStateRecord
{
    public string LastInstalledBuildId { get; set; } = "";
    public string LastAttemptedBuildId { get; set; } = "";
    public string LastAttemptUtc { get; set; } = "";
    public string LastCheckUtc { get; set; } = "";
    public string LastSource { get; set; } = "";
    public string PendingPostUpdateBuildId { get; set; } = "";
    public List<string> PendingCompleteItems { get; set; } = [];
}

public static class SyncPathHelper
{
    private static readonly HashSet<string> RetailMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".z64", ".v64", ".n64", ".iso", ".chd", ".bin", ".cue", ".img"
    };

    public static bool IsRetailMediaFile(string path)
    {
        string ext = Path.GetExtension(path);
        return !string.IsNullOrEmpty(ext) && RetailMediaExtensions.Contains(ext);
    }

    public static string NormalizeForwardSlashes(string path)
        => path.Replace('\\', '/').TrimStart('/');

    public static string SanitizeSegment(string raw, string fallback = "item")
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw.Trim())
        {
            if (invalid.Contains(c) || c == '/' || c == '\\')
                sb.Append('_');
            else
                sb.Append(c);
        }
        string result = sb.ToString().Trim('.', ' ');
        return string.IsNullOrWhiteSpace(result) ? fallback : result;
    }

    public static string SlugifyGameId(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "game";
        var sb = new StringBuilder(title.Length);
        bool prevDash = false;
        foreach (char ch in title.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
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
        string slug = sb.ToString().Trim('-');
        return string.IsNullOrEmpty(slug) ? "game" : slug;
    }

    public static string GetSafeSubPath(string rootDir, string relativePath)
    {
        string normalized = NormalizeForwardSlashes(relativePath);
        string[] parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string part in parts)
        {
            if (part is "." or "..")
                throw new InvalidOperationException($"Unsafe relative path segment: {relativePath}");
        }
        string fullRoot = Path.GetFullPath(rootDir);
        string combined = Path.GetFullPath(Path.Combine(new[] { fullRoot }.Concat(parts).ToArray()));
        string rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        if (!combined.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(combined, fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Path escapes root: {relativePath}");
        }
        return combined;
    }

    public static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct = default)
    {
        await using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 1024 * 1024,
            useAsync: true);
        using var sha = SHA256.Create();
        byte[] hash = await sha.ComputeHashAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string ComputeSha256(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1024 * 1024);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
    }

    public static bool IsElfBinary(string filePath)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> magic = stackalloc byte[4];
            return fs.Read(magic) == 4
                && magic[0] == 0x7F
                && magic[1] == (byte)'E'
                && magic[2] == (byte)'L'
                && magic[3] == (byte)'F';
        }
        catch
        {
            return false;
        }
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.0} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} GB";
    }
}

public sealed class TransferPauseGate
{
    private readonly object _lock = new();
    private volatile bool _paused;
    private TaskCompletionSource<bool>? _resumeTcs;

    public bool IsPaused => _paused;

    public void Pause()
    {
        lock (_lock)
        {
            if (_paused) return;
            _paused = true;
            _resumeTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public void Resume()
    {
        TaskCompletionSource<bool>? tcs;
        lock (_lock)
        {
            _paused = false;
            tcs = _resumeTcs;
            _resumeTcs = null;
        }
        tcs?.TrySetResult(true);
    }

    public Task WaitIfPausedAsync(CancellationToken ct = default)
    {
        Task? waitTask;
        lock (_lock)
        {
            if (!_paused)
            {
                return ct.IsCancellationRequested
                    ? Task.FromCanceled(ct)
                    : Task.CompletedTask;
            }
            _resumeTcs ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            waitTask = _resumeTcs.Task;
        }
        return ct.CanBeCanceled ? waitTask.WaitAsync(ct) : waitTask;
    }
}
