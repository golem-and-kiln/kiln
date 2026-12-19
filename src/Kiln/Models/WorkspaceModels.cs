using System.Text.Json.Serialization;
using DecompObserver.Services;
using Golem.Sync;

namespace DecompObserver.Models;

public sealed class GolemWorkspaceConfig
{
    public int SchemaVersion { get; set; } = 1;
    public string? DefaultWorkspaceRoot { get; set; }
    public bool AutoDiscoverHubRoot { get; set; } = true;
    public bool SearchFoldersRecursively { get; set; } = false;
    public bool DownloadToolsAsNeeded { get; set; } = true;
    public List<RomSourceFolderEntry> RomSourceFolders { get; set; } = [];
    public List<ConnectedRomEntry> ConnectedRoms { get; set; } = [];
    public List<WatchedRootEntry> WatchedRoots { get; set; } = [];
    public List<ConnectedProjectEntry> ConnectedProjects { get; set; } = [];
    public List<ReferenceLibraryLinkEntry> ReferenceFolders { get; set; } = [];
    public List<CommunityPortEntry> CommunityPorts { get; set; } = [];
    public List<ModProjectEntry> ModProjects { get; set; } = [];
    public string? LastModParentFolder { get; set; }
    public int ModSnapshotStalenessDays { get; set; } = 3;
    public string? LlmNotes { get; set; }
    public bool PinCustomToolchainFirst { get; set; } = false;
    public List<CustomToolchainItem> CustomToolchainItems { get; set; } = [];
    public string? SteamGridDbApiKey { get; set; }
    public HandheldSyncSettings HandheldSync { get; set; } = new();
    public string? UpdatedAtUtc { get; set; }
}

public sealed class HandheldSyncSettings
{
    public string DeviceAlias { get; set; } = "";
    public int ListenPort { get; set; } = 53319;
    public string ManualTargetHost { get; set; } = "";
    public int ManualTargetPort { get; set; } = 53318;
    public bool EnableLanReceiver { get; set; } = true;
    public string PeerId { get; set; } = "";
    public string ConnectionPin { get; set; } = "";
    public bool RequireConnectionPin { get; set; } = true;
    public List<PairedPeerRecord> PairedDevices { get; set; } = [];
}

public sealed class ReferenceLibraryLinkEntry
{
    public string Path { get; set; } = "";
    public string Label { get; set; } = "";
    public string? Category { get; set; }
    public string? Platform { get; set; }
    public string? AddedAtUtc { get; set; }
}

public sealed class ReferenceLibraryEntry
{
    public string Title { get; set; } = "";
    public string RawFolderName { get; set; } = "";
    public string Platform { get; set; } = "multi";
    public string Category { get; set; } = "decomp";
    public string MaterialType { get; set; } = "Reference codebase";
    public string Path { get; set; } = "";
    public string? UpstreamUrl { get; set; }
    public string Summary { get; set; } = "";
    public int SourceFileCount { get; set; }
    public long SizeBytes { get; set; }
    public bool IsLinkedExternal { get; set; }
    public bool IsMissing { get; set; }
    public bool ReadOnlyVanilla { get; set; } = true;
}

public sealed class RomSourceFolderEntry
{
    public string Path { get; set; } = "";
    public string Label { get; set; } = "";
    public string? AddedAtUtc { get; set; }
    public string? LastScannedUtc { get; set; }
}

public sealed class ConnectedRomEntry
{
    public string Id { get; set; } = "";
    public string RomName { get; set; } = "";
    public string Title { get; set; } = "";
    public string Platform { get; set; } = PlatformIds.Ps2;
    public string RomFilePath { get; set; } = "";
    public string OriginalSourcePath { get; set; } = "";
    public string SourceFolderPath { get; set; } = "";
    public bool IsCopiedToGolem { get; set; }
    public List<string> CompanionFiles { get; set; } = [];
    public long SizeBytes { get; set; }
    public long EstimatedCodeBytes { get; set; }
    public string? EstimatedCodeSource { get; set; }
    public int EstimatedCodeVersion { get; set; }
    public long EstimatedSdkBytes { get; set; }
    public int EstimatedFunctionCount { get; set; }
    public List<string> DetectedMiddleware { get; set; } = [];
    public string SemanticDir { get; set; } = "";
    public string PcPortDir { get; set; } = "";
    public string? AddedAtUtc { get; set; }
}

public sealed class DiscoveredRomCandidate
{
    public string RomName { get; set; } = "";
    public string FileName { get; set; } = "";
    public string FullPath { get; set; } = "";
    public string RelativeDisplayPath { get; set; } = "";
    public string DetectedPlatform { get; set; } = PlatformIds.Ps2;
    public long SizeBytes { get; set; }
    public List<string> CompanionFiles { get; set; } = [];
    public bool AlreadyConnected { get; set; }
}

public sealed class RomFolderScanResult
{
    public string FolderPath { get; set; } = "";
    public List<DiscoveredRomCandidate> Candidates { get; set; } = [];
    public int IgnoredNonRomCount { get; set; }
    public long TotalCandidateBytes { get; set; }
}

public sealed class DiscoveredPcGameCandidate
{
    public string Title { get; set; } = "";
    public string InstallDir { get; set; } = "";
    public string RelativeDisplayPath { get; set; } = "";
    public string MainExeRelative { get; set; } = "";
    public List<string> SelectedBinaries { get; set; } = [];
    public string Architecture { get; set; } = "Unknown";
    public long SizeBytes { get; set; }
    public bool AlreadyConnected { get; set; }
    public PcGameScanResult ScanResult { get; set; } = new();
}

public sealed class SmartGameFolderScanResult
{
    public string FolderPath { get; set; } = "";
    public bool RecursiveUsed { get; set; }
    public bool HadSubdirectories { get; set; }
    public List<DiscoveredRomCandidate> RomCandidates { get; set; } = [];
    public List<DiscoveredPcGameCandidate> PcGameCandidates { get; set; } = [];
    public int IgnoredFileCount { get; set; }
}

public sealed record RomCopyProgress(
    int CurrentIndex,
    int TotalCount,
    string CurrentFileName,
    double OverallPercent,
    string Message,
    string? ItemKey = null,
    double ItemPercent = 0.0,
    string? ItemPhase = null,
    long? EstimatedCodeBytes = null);

public sealed class WatchedRootEntry
{
    public string Path { get; set; } = "";
    public string Label { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string? AddedAtUtc { get; set; }
}

public sealed class ConnectedProjectEntry
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Platform { get; set; } = PlatformIds.Ps2;
    public string RootPath { get; set; } = "";
    public string Mode { get; set; } = "semantic";
    public bool WriteLocalManifest { get; set; } = true;
    public ProjectSlotMap Slots { get; set; } = new();
    public string? AddedAtUtc { get; set; }
}

public sealed class ProjectSlotMap
{
    [JsonPropertyName("retail_media")]
    public string? RetailMedia { get; set; }

    [JsonPropertyName("recomp")]
    public string? Recomp { get; set; }

    [JsonPropertyName("decomp")]
    public string? Decomp { get; set; }

    [JsonPropertyName("port")]
    public string? Port { get; set; }

    [JsonPropertyName("progress")]
    public string? Progress { get; set; }
}

public sealed class GolemProjectManifest
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("platform")]
    public string Platform { get; set; } = PlatformIds.Ps2;

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "semantic";

    [JsonPropertyName("slots")]
    public ProjectSlotMap Slots { get; set; } = new();
}

public sealed class SlotStatusSummary
{
    public bool HasRetailMedia { get; set; }
    public bool HasRecomp { get; set; }
    public bool HasDecomp { get; set; }
    public bool HasPort { get; set; }
    public bool HasProgress { get; set; }
    public bool HasManifest { get; set; }
}

public sealed class FolderInspectionResult
{
    public string RootPath { get; set; } = "";
    public string SuggestedTitle { get; set; } = "";
    public string DetectedPlatform { get; set; } = PlatformIds.Ps2;
    public string PlatformConfidence { get; set; } = "unknown";
    public string SuggestedMode { get; set; } = "semantic";
    public string? ExistingManifestPath { get; set; }
    public ProjectSlotMap DetectedSlots { get; set; } = new();
    public SlotStatusSummary SlotStatus { get; set; } = new();
    public List<string> Notes { get; set; } = [];
}

public sealed class ResolvedProjectRecord
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Platform { get; set; } = "";
    public string RootPath { get; set; } = "";
    public string Mode { get; set; } = "semantic";
    public string Source { get; set; } = "Hub";
    public bool IsRomManaged { get; set; }
    public bool IsRomCopied { get; set; }
    public bool IsRomDisconnected { get; set; }
    public string? RomFilePath { get; set; }
    public string? RomSourceFolder { get; set; }
    public string? PcInstallDir { get; set; }
    public string? SemanticDir { get; set; }
    public string? PcPortDir { get; set; }
    public string? ManifestPath { get; set; }
    public bool WriteLocalManifest { get; set; } = true;
    public ProjectSlotMap Slots { get; set; } = new();
    public SlotStatusSummary SlotStatus { get; set; } = new();
    public GameCanvasSnapshot Snapshot { get; set; } = new();
}

public sealed class GolemAiContextSnapshot
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("generated_at_utc")]
    public string GeneratedAtUtc { get; set; } = "";

    [JsonPropertyName("golem_root")]
    public string GolemRoot { get; set; } = "";

    [JsonPropertyName("toolchain_root")]
    public string ToolchainRoot { get; set; } = "";

    [JsonPropertyName("roms_root")]
    public string RomsRoot { get; set; } = "";

    [JsonPropertyName("semantic_root")]
    public string SemanticRoot { get; set; } = "";

    [JsonPropertyName("pc_port_root")]
    public string PcPortRoot { get; set; } = "";

    [JsonPropertyName("vault_root")]
    public string VaultRoot { get; set; } = "";

    [JsonPropertyName("reference_library_root")]
    public string ReferenceLibraryRoot { get; set; } = "";

    [JsonPropertyName("blueprints_root")]
    public string BlueprintsRoot { get; set; } = "";

    [JsonPropertyName("for_agents_path")]
    public string ForAgentsPath { get; set; } = "";

    [JsonPropertyName("hub_root")]
    public string HubRoot { get; set; } = "";

    [JsonPropertyName("default_workspace_root")]
    public string? DefaultWorkspaceRoot { get; set; }

    [JsonPropertyName("download_tools_as_needed")]
    public bool DownloadToolsAsNeeded { get; set; } = true;

    [JsonPropertyName("rom_source_folders")]
    public List<AiRomSourceFolderEntry> RomSourceFolders { get; set; } = [];

    [JsonPropertyName("watched_roots")]
    public List<AiWatchedRootEntry> WatchedRoots { get; set; } = [];

    [JsonPropertyName("active_selection")]
    public AiActiveSelection ActiveSelection { get; set; } = new();

    [JsonPropertyName("toolchain")]
    public List<AiToolchainEntry> Toolchain { get; set; } = [];

    [JsonPropertyName("projects")]
    public List<AiProjectEntry> Projects { get; set; } = [];

    [JsonPropertyName("reference_library")]
    public List<AiReferenceLibraryEntry> ReferenceLibrary { get; set; } = [];

    [JsonPropertyName("blueprints")]
    public List<AiBlueprintEntry> Blueprints { get; set; } = [];

    [JsonPropertyName("community_ports")]
    public List<AiCommunityPortEntry> CommunityPorts { get; set; } = [];

    [JsonPropertyName("mods")]
    public List<AiModProjectEntry> Mods { get; set; } = [];

    [JsonPropertyName("agent_notes")]
    public AiAgentNotes AgentNotes { get; set; } = new();
}

public sealed class AiReferenceLibraryEntry
{
    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("platform")]
    public string Platform { get; set; } = "";

    [JsonPropertyName("category")]
    public string Category { get; set; } = "";

    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    [JsonPropertyName("upstream_url")]
    public string? UpstreamUrl { get; set; }

    [JsonPropertyName("source_files")]
    public int SourceFiles { get; set; }

    [JsonPropertyName("size_bytes")]
    public long SizeBytes { get; set; }

    [JsonPropertyName("summary")]
    public string Summary { get; set; } = "";

    [JsonPropertyName("read_only_vanilla")]
    public bool ReadOnlyVanilla { get; set; } = true;
}

public sealed class AiAgentNotes
{
    [JsonPropertyName("source_organization")]
    public string SourceOrganization { get; set; } = "";

    [JsonPropertyName("pc_port_standards")]
    public string PcPortStandards { get; set; } = "";

    [JsonPropertyName("user_notes")]
    public string UserNotes { get; set; } = "";
}

public sealed class AiRomSourceFolderEntry
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    [JsonPropertyName("label")]
    public string Label { get; set; } = "";

    [JsonPropertyName("last_scanned_utc")]
    public string? LastScannedUtc { get; set; }
}

public sealed class AiWatchedRootEntry
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    [JsonPropertyName("label")]
    public string Label { get; set; } = "";

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }
}

public sealed class AiActiveSelection
{
    [JsonPropertyName("platform")]
    public string Platform { get; set; } = "";

    [JsonPropertyName("game")]
    public string? Game { get; set; }

    [JsonPropertyName("view")]
    public string View { get; set; } = "";
}

public sealed class AiToolchainEntry
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("scope")]
    public string Scope { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("required")]
    public bool Required { get; set; }

    [JsonPropertyName("status")]
    public string Status { get; set; } = "";

    [JsonPropertyName("path")]
    public string? Path { get; set; }

    [JsonPropertyName("version")]
    public string? Version { get; set; }
}

public sealed class AiSlotState
{
    [JsonPropertyName("path")]
    public string? Path { get; set; }

    [JsonPropertyName("exists")]
    public bool Exists { get; set; }
}

public sealed class AiProjectEntry
{
    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("platform")]
    public string Platform { get; set; } = "";

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "";

    [JsonPropertyName("source")]
    public string Source { get; set; } = "";

    [JsonPropertyName("is_rom_copied")]
    public bool IsRomCopied { get; set; }

    [JsonPropertyName("is_disconnected")]
    public bool IsRomDisconnected { get; set; }

    [JsonPropertyName("rom_path")]
    public string? RomPath { get; set; }

    [JsonPropertyName("pc_install_dir")]
    public string? PcInstallDir { get; set; }

    [JsonPropertyName("intake_dir")]
    public string? IntakeDir { get; set; }

    [JsonPropertyName("pc_deploy")]
    public AiPcDeployState? PcDeploy { get; set; }

    [JsonPropertyName("semantic_dir")]
    public string? SemanticDir { get; set; }

    [JsonPropertyName("pc_port_dir")]
    public string? PcPortDir { get; set; }

    [JsonPropertyName("port_log_path")]
    public string? PortLogPath { get; set; }

    [JsonPropertyName("root_path")]
    public string RootPath { get; set; } = "";

    [JsonPropertyName("manifest_path")]
    public string? ManifestPath { get; set; }

    [JsonPropertyName("decomp_pct")]
    public string DecompPct { get; set; } = "";

    [JsonPropertyName("port_pct")]
    public string PortPct { get; set; } = "";

    [JsonPropertyName("open_bug_report_count")]
    public int OpenBugReportCount { get; set; }

    [JsonPropertyName("bug_reports")]
    public List<AiBugReportEntry> BugReports { get; set; } = [];

    [JsonPropertyName("slots")]
    public Dictionary<string, AiSlotState> Slots { get; set; } = new();

    [JsonPropertyName("steps")]
    public List<AiStepEntry> Steps { get; set; } = [];
}

public sealed class AiStepEntry
{
    [JsonPropertyName("step")]
    public string Step { get; set; } = "";

    [JsonPropertyName("label")]
    public string Label { get; set; } = "";

    [JsonPropertyName("value")]
    public string Value { get; set; } = "";

    [JsonPropertyName("percent")]
    public double Percent { get; set; }
}

public sealed class AiBugReportEntry
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("status")]
    public string Status { get; set; } = "open";

    [JsonPropertyName("timestamp")]
    public string Timestamp { get; set; } = "";

    [JsonPropertyName("vblank")]
    public string VBlank { get; set; } = "";

    [JsonPropertyName("note_preview")]
    public string NotePreview { get; set; } = "";

    [JsonPropertyName("origin")]
    public string Origin { get; set; } = "player";

    [JsonPropertyName("requires_user_inspection")]
    public bool RequiresUserInspection { get; set; }

    [JsonPropertyName("inspection_reason")]
    public string InspectionReason { get; set; } = "";

    [JsonPropertyName("unpacked_dir")]
    public string UnpackedDir { get; set; } = "";

    [JsonPropertyName("zip_size_bytes")]
    public long ZipSizeBytes { get; set; }

    [JsonPropertyName("files")]
    public List<string> Files { get; set; } = [];
}

public sealed class AiPcDeployState
{
    [JsonPropertyName("is_deployed")]
    public bool IsDeployed { get; set; }

    [JsonPropertyName("deployed_files")]
    public int DeployedFiles { get; set; }

    [JsonPropertyName("backed_up_files")]
    public int BackedUpFiles { get; set; }

    [JsonPropertyName("stage_files")]
    public int StageFiles { get; set; }

    [JsonPropertyName("stage_dir")]
    public string? StageDir { get; set; }
}

public sealed class CustomToolchainItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string SourceKind { get; set; } = "local"; // "local", "github", "url", "pip"
    public string LocalPath { get; set; } = "";
    public string GitHubRepo { get; set; } = "";
    public string AssetRegex { get; set; } = "";
    public string DirectDownloadUrl { get; set; } = "";
    public string PipPackages { get; set; } = "";
    public string WebsiteUrl { get; set; } = "";
    public string? AddedAtUtc { get; set; }

    public ToolchainToolDef ToToolDef()
    {
        string normalizedRepo = NormalizeGitHubRepo(GitHubRepo);
        string kind = (SourceKind ?? "local").Trim().ToLowerInvariant();
        ToolchainInstallKind installKind = kind switch
        {
            "github" => ToolchainInstallKind.GitHubRelease,
            "url" => ToolchainInstallKind.DirectUrl,
            "pip" => ToolchainInstallKind.PipPackageGroup,
            _ => ToolchainInstallKind.VisitAndImport
        };

        string[] pipList = (PipPackages ?? "")
            .Split([' ', ',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        string directFile = $"{Id}.zip";
        if (!string.IsNullOrWhiteSpace(DirectDownloadUrl) && Uri.TryCreate(DirectDownloadUrl.Trim(), UriKind.Absolute, out Uri? dlUri))
        {
            string candidate = Path.GetFileName(dlUri.AbsolutePath);
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                directFile = candidate;
            }
        }

        string effectiveWebsite = !string.IsNullOrWhiteSpace(WebsiteUrl)
            ? WebsiteUrl.Trim()
            : (kind == "github" && !string.IsNullOrWhiteSpace(normalizedRepo)
                ? $"https://github.com/{normalizedRepo}"
                : "");

        return new ToolchainToolDef
        {
            Id = Id,
            Scope = "custom",
            Name = Name,
            Description = Description,
            CategoryTag = "CUSTOM",
            InstallKind = installKind,
            IsOptional = true,
            WebsiteUrl = effectiveWebsite,
            GitHubRepo = normalizedRepo,
            AssetRegex = string.IsNullOrWhiteSpace(AssetRegex) ? @"(?i)\.(zip|7z|exe)$" : AssetRegex.Trim(),
            DirectDownloadUrl = (DirectDownloadUrl ?? "").Trim(),
            DirectFileName = directFile,
            PipPackages = pipList
        };
    }

    public static string NormalizeGitHubRepo(string? input)
    {
        string raw = (input ?? "").Trim();
        if (string.IsNullOrWhiteSpace(raw)) return "";
        if (Uri.TryCreate(raw, UriKind.Absolute, out Uri? uri)
            && uri.Host.Contains("github.com", StringComparison.OrdinalIgnoreCase))
        {
            string[] segs = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length >= 2)
            {
                return $"{segs[0]}/{segs[1].Replace(".git", "", StringComparison.OrdinalIgnoreCase)}";
            }
        }
        return raw.Trim('/');
    }
}
