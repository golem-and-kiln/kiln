namespace DecompObserver.Models;

public enum ToolchainInstallKind
{
    Bundled,
    GitHubRelease,
    DirectUrl,
    PipPackageGroup,
    VisitAndImport,
    OptionalLinuxGuide
}

public enum ToolchainStatus
{
    Installed,
    BundledReady,
    DetectedExternal,
    NotInstalled
}

public sealed record ToolchainScopeInfo(
    string Id,
    string Label,
    string AccentHex,
    string Description);

public sealed class ToolchainToolDef
{
    public required string Id { get; init; }
    public required string Scope { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required string CategoryTag { get; init; }
    public required ToolchainInstallKind InstallKind { get; init; }
    public bool IsOptional { get; init; }
    public bool IsOsSpecific { get; init; }
    public string WebsiteUrl { get; init; } = "";
    public string GitHubRepo { get; init; } = "";
    public string AssetRegex { get; init; } = "";
    public string DirectDownloadUrl { get; init; } = "";
    public string DirectFileName { get; init; } = "";
    public string[] MirrorUrls { get; init; } = [];
    public string[] PipPackages { get; init; } = [];
    public string[] ExpectedMarkerFiles { get; init; } = [];
    public string[] HubFallbackSubpaths { get; init; } = [];
    public string[] SystemPathCommands { get; init; } = [];
    public long EstimatedInstalledBytes { get; init; }
}

public sealed record ToolchainScanResult(
    ToolchainStatus Status,
    string? ResolvedPath,
    string? VersionLabel,
    string? Note);

public sealed record ToolchainProgress(
    double Percent,
    string Message,
    bool IsIndeterminate = false);

public sealed class ToolchainManifest
{
    public string ToolId { get; set; } = "";
    public string Scope { get; set; } = "";
    public string Source { get; set; } = "";
    public string VersionTag { get; set; } = "";
    public string InstalledAtUtc { get; set; } = "";
    public string? ResolvedMarker { get; set; }
}

public sealed class ToolchainLatestInfo
{
    public string ToolId { get; set; } = "";
    public string LatestVersion { get; set; } = "";
    public long AssetSizeBytes { get; set; }
    public string CheckedAtUtc { get; set; } = "";
}

public sealed record ToolchainUpdateCandidate(
    ToolchainToolDef Tool,
    string CurrentVersion,
    string LatestVersion,
    long EstimatedBytes);

public sealed record ToolchainCheckResult(
    IReadOnlyList<ToolchainUpdateCandidate> Updates,
    int CheckedCount,
    int ErrorCount,
    string? LastError);

public sealed record ToolchainToolInstallOutcome(
    string ToolId,
    string Scope,
    string Name,
    bool Succeeded,
    string Status,
    string? Path,
    string? Version,
    string? Error);

public sealed record ToolchainEnsureResult(
    string TargetScope,
    IReadOnlyList<ToolchainToolInstallOutcome> Installed,
    IReadOnlyList<ToolchainToolInstallOutcome> AlreadyReady,
    IReadOnlyList<ToolchainToolInstallOutcome> Failed,
    IReadOnlyList<ToolchainToolDef> ManualRequired,
    bool AllRequiredReady);
