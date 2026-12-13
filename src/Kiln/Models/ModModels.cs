using System.Text.Json.Serialization;

namespace DecompObserver.Models;

public static class ModOriginIds
{
    public const string Pc = "pc";
    public const string ConsolePort = "console_port";
    public const string CommunitySdkMod = "community_sdk_mod";
    public const string CommunityRecompMod = "community_recomp_mod";
    public const string Patcher = "patcher";
    public const string Collection = "collection";
}

public static class ModApproachIds
{
    public const string Standard = "standard";
    public const string SdkNative = "sdk_native";
    public const string SourceFork = "source_fork";
    public const string BinaryOverride = "binary_override";
}

public static class CommunityPortTierIds
{
    public const string OfficialSdk = "official_sdk";
    public const string BareRecomp = "bare_recomp";
}

public static class ModStatusIds
{
    public const string Active = "active";
    public const string OnHold = "on_hold";
    public const string Shipped = "shipped";
    public const string Archived = "archived";
}

public enum ModSetupMode
{
    AdoptExisting,
    SeparateWorkspaceExternalVanilla,
    WrapInPlace,
    RegisterStandalone
}

public enum ModFolderLayoutKind
{
    GolemManifest,
    StructuredExisting,
    RawInstall,
    CollectionParent,
    PatcherFolder,
    EmptyOrUnknown
}

public enum ModFileChangeKind
{
    Added,
    Modified,
    Deleted
}

public sealed class ModProjectEntry
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Origin { get; set; } = ModOriginIds.Pc;
    public string Platform { get; set; } = PlatformIds.Pc;
    public string Status { get; set; } = ModStatusIds.Active;
    public string? HoldNote { get; set; }
    public string? ModOverview { get; set; }
    public List<string> BlueprintIds { get; set; } = [];
    public List<string> CustomScopeNotes { get; set; } = [];
    public List<string> Tags { get; set; } = [];
    public string? CollectionId { get; set; }

    public string WorkspaceRoot { get; set; } = "";
    public string VanillaPath { get; set; } = "";
    public string ModdedPath { get; set; } = "";
    public string WorkshopPath { get; set; } = "";
    public string? DecompPath { get; set; }
    public string? ExeRelativePath { get; set; }

    public bool UseHardlinks { get; set; }
    public List<string> PreservePaths { get; set; } = CreateDefaultPreservePaths();
    public List<string> FavoriteFiles { get; set; } = [];
    public string? SourceProjectTitle { get; set; }
    public string? CommunityPortId { get; set; }
    public string? ModApproach { get; set; }
    public string? UpstreamPortUrl { get; set; }
    public string? PortSourcePath { get; set; }
    public string? ReferenceSdkPath { get; set; }

    public string? LastSnapshotId { get; set; }
    public string? LastSnapshotUtc { get; set; }
    public string? StalenessDismissedUtc { get; set; }
    public string? StalenessDismissedFingerprint { get; set; }
    public string? AddedAtUtc { get; set; }
    public string? UpdatedAtUtc { get; set; }

    public static List<string> CreateDefaultPreservePaths() =>
    [
        "User Data/",
        "save/",
        "saves/",
        "userdata/",
        "profiles/",
        "screenshots/",
        "*.sav",
        "*.log",
        "!console.txt"
    ];
}

public sealed class GolemModManifest
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("origin")]
    public string Origin { get; set; } = ModOriginIds.Pc;

    [JsonPropertyName("platform")]
    public string Platform { get; set; } = PlatformIds.Pc;

    [JsonPropertyName("status")]
    public string Status { get; set; } = ModStatusIds.Active;

    [JsonPropertyName("hold_note")]
    public string? HoldNote { get; set; }

    [JsonPropertyName("mod_overview")]
    public string? ModOverview { get; set; }

    [JsonPropertyName("blueprint_ids")]
    public List<string> BlueprintIds { get; set; } = [];

    [JsonPropertyName("custom_scope_notes")]
    public List<string> CustomScopeNotes { get; set; } = [];

    [JsonPropertyName("tags")]
    public List<string> Tags { get; set; } = [];

    [JsonPropertyName("collection_id")]
    public string? CollectionId { get; set; }

    [JsonPropertyName("vanilla_path")]
    public string VanillaPath { get; set; } = "";

    [JsonPropertyName("modded_path")]
    public string ModdedPath { get; set; } = "";

    [JsonPropertyName("workshop_path")]
    public string WorkshopPath { get; set; } = "";

    [JsonPropertyName("decomp_path")]
    public string? DecompPath { get; set; }

    [JsonPropertyName("exe_relative_path")]
    public string? ExeRelativePath { get; set; }

    [JsonPropertyName("use_hardlinks")]
    public bool UseHardlinks { get; set; }

    [JsonPropertyName("preserve_paths")]
    public List<string> PreservePaths { get; set; } = [];

    [JsonPropertyName("favorite_files")]
    public List<string> FavoriteFiles { get; set; } = [];

    [JsonPropertyName("source_project_title")]
    public string? SourceProjectTitle { get; set; }

    [JsonPropertyName("community_port_id")]
    public string? CommunityPortId { get; set; }

    [JsonPropertyName("mod_approach")]
    public string? ModApproach { get; set; }

    [JsonPropertyName("upstream_port_url")]
    public string? UpstreamPortUrl { get; set; }

    [JsonPropertyName("port_source_path")]
    public string? PortSourcePath { get; set; }

    [JsonPropertyName("reference_sdk_path")]
    public string? ReferenceSdkPath { get; set; }

    [JsonPropertyName("updated_at_utc")]
    public string? UpdatedAtUtc { get; set; }
}

public sealed class ModFileDiffEntry
{
    public string RelativePath { get; set; } = "";
    public ModFileChangeKind Kind { get; set; }
    public long ModdedSizeBytes { get; set; }
    public long VanillaSizeBytes { get; set; }
    public DateTime? LastWriteUtc { get; set; }
    public bool IsFavorite { get; set; }
}

public sealed class ModDiffSummary
{
    public int AddedCount { get; set; }
    public int ModifiedCount { get; set; }
    public int DeletedCount { get; set; }
    public int TotalChangedCount { get; set; }
    public long TotalChangedBytes { get; set; }
    public List<ModFileDiffEntry> Changes { get; set; } = [];
    public bool IsVanillaMissing { get; set; }
    public bool IsModdedMissing { get; set; }
    public string? DiffSource { get; set; }
    public long ScanDurationMs { get; set; }
    public DateTime? LatestEditUtc { get; set; }
}

public sealed class SiloedModEntry
{
    public int LoadOrder { get; set; }
    public string FolderName { get; set; } = "";
    public string FolderPath { get; set; } = "";
    public string? ManifestPath { get; set; }
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Category { get; set; } = "";
    public string Source { get; set; } = "custom";
    public bool DefaultEnabled { get; set; } = true;
    public bool Enabled { get; set; } = true;
    public string? VanillaBehavior { get; set; }
    public string? ModdedBehavior { get; set; }
    public string? ApplyMode { get; set; }
    public List<string> Files { get; set; } = [];
}

public sealed class ModSnapshotFileRecord
{
    [JsonPropertyName("relative_path")]
    public string RelativePath { get; set; } = "";

    [JsonPropertyName("kind")]
    public ModFileChangeKind Kind { get; set; }

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = "";

    [JsonPropertyName("size_bytes")]
    public long SizeBytes { get; set; }

    [JsonPropertyName("compressed_bytes")]
    public long CompressedBytes { get; set; }
}

public sealed class ModSnapshotManifest
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("note")]
    public string? Note { get; set; }

    [JsonPropertyName("created_at_utc")]
    public string CreatedAtUtc { get; set; } = "";

    [JsonPropertyName("file_count")]
    public int FileCount { get; set; }

    [JsonPropertyName("total_bytes")]
    public long TotalBytes { get; set; }

    [JsonPropertyName("files")]
    public List<ModSnapshotFileRecord> Files { get; set; } = [];
}

public sealed class ModSnapshotStoreStats
{
    public int SnapshotCount { get; set; }
    public int BlobCount { get; set; }
    public long ObjectsBytes { get; set; }
    public List<ModSnapshotManifest> Snapshots { get; set; } = [];
}

public sealed class ModSnapshotConsolidateResult
{
    public bool Success { get; set; }
    public int DeletedSnapshots { get; set; }
    public int DeletedBlobs { get; set; }
    public long ReclaimedBytes { get; set; }
    public ModSnapshotManifest? NewSnapshot { get; set; }
    public string Message { get; set; } = "";
}

public sealed class ModStalenessInfo
{
    public bool IsStale { get; set; }
    public int DaysSinceLastSnapshot { get; set; }
    public int ChangedCount { get; set; }
    public string Message { get; set; } = "";
}

public sealed class ModFolderInspection
{
    public string RootPath { get; set; } = "";
    public ModFolderLayoutKind LayoutKind { get; set; } = ModFolderLayoutKind.EmptyOrUnknown;
    public string SuggestedTitle { get; set; } = "";
    public string SuggestedOrigin { get; set; } = ModOriginIds.Pc;
    public string SuggestedPlatform { get; set; } = PlatformIds.Pc;
    public string? DetectedVanillaPath { get; set; }
    public string? DetectedModdedPath { get; set; }
    public string? DetectedWorkshopPath { get; set; }
    public string? DetectedDecompPath { get; set; }
    public string? DetectedExeRelative { get; set; }
    public GolemModManifest? ExistingManifest { get; set; }
    public List<string> SubGameFolders { get; set; } = [];
    public List<string> Notes { get; set; } = [];
    public bool IsNtfsSameVolumeCapable { get; set; }
}

public sealed class ModScanCandidate
{
    public string FolderPath { get; set; } = "";
    public string Title { get; set; } = "";
    public string Origin { get; set; } = ModOriginIds.Pc;
    public ModFolderLayoutKind LayoutKind { get; set; }
    public bool AlreadyConnected { get; set; }
    public ModFolderInspection Inspection { get; set; } = new();
}

public sealed class ModPrepareRequest
{
    public string SourceFolderPath { get; set; } = "";
    public string DestinationWorkspaceRoot { get; set; } = "";
    public string Title { get; set; } = "";
    public string Origin { get; set; } = ModOriginIds.Pc;
    public string Platform { get; set; } = PlatformIds.Pc;
    public string Status { get; set; } = ModStatusIds.Active;
    public string? HoldNote { get; set; }
    public string? ModOverview { get; set; }
    public List<string> BlueprintIds { get; set; } = [];
    public List<string> CustomScopeNotes { get; set; } = [];
    public List<string> Tags { get; set; } = [];
    public string? CollectionId { get; set; }
    public ModSetupMode SetupMode { get; set; } = ModSetupMode.AdoptExisting;
    public bool UseHardlinks { get; set; }
    public bool CreateWorkshopDirs { get; set; } = true;
    public string? VanillaPathOverride { get; set; }
    public string? ModdedPathOverride { get; set; }
    public string? WorkshopPathOverride { get; set; }
    public string? DecompPathOverride { get; set; }
    public string? ExeRelativeOverride { get; set; }
    public string? SourceProjectTitle { get; set; }
    public string? CommunityPortId { get; set; }
    public string? ModApproach { get; set; }
    public string? UpstreamPortUrl { get; set; }
    public string? PortSourcePath { get; set; }
    public string? ReferenceSdkPath { get; set; }
    public ModSdkContract? InitialContract { get; set; }
}

public sealed class ModTunableDef
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("group")]
    public string Group { get; set; } = "General";

    [JsonPropertyName("label")]
    public string Label { get; set; } = "";

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("type")]
    public string Type { get; set; } = "number";

    [JsonPropertyName("file")]
    public string File { get; set; } = "";

    [JsonPropertyName("binding")]
    public string Binding { get; set; } = "key_value";

    [JsonPropertyName("key")]
    public string Key { get; set; } = "";

    [JsonPropertyName("pattern")]
    public string? Pattern { get; set; }

    [JsonPropertyName("min")]
    public double Min { get; set; }

    [JsonPropertyName("max")]
    public double Max { get; set; } = 100.0;

    [JsonPropertyName("step")]
    public double Step { get; set; } = 1.0;

    [JsonPropertyName("default_value")]
    public string? DefaultValue { get; set; }

    [JsonPropertyName("current_value")]
    public string? CurrentValue { get; set; }
}

public sealed class ModTunablesDocument
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("tunables")]
    public List<ModTunableDef> Tunables { get; set; } = [];
}

public sealed class AiModProjectEntry
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("origin")]
    public string Origin { get; set; } = "";

    [JsonPropertyName("platform")]
    public string Platform { get; set; } = "";

    [JsonPropertyName("status")]
    public string Status { get; set; } = "";

    [JsonPropertyName("hold_note")]
    public string? HoldNote { get; set; }

    [JsonPropertyName("mod_overview")]
    public string? ModOverview { get; set; }

    [JsonPropertyName("blueprint_ids")]
    public List<string> BlueprintIds { get; set; } = [];

    [JsonPropertyName("custom_scope_notes")]
    public List<string> CustomScopeNotes { get; set; } = [];

    [JsonPropertyName("tags")]
    public List<string> Tags { get; set; } = [];

    [JsonPropertyName("workspace_root")]
    public string WorkspaceRoot { get; set; } = "";

    [JsonPropertyName("vanilla_path")]
    public string VanillaPath { get; set; } = "";

    [JsonPropertyName("modded_path")]
    public string ModdedPath { get; set; } = "";

    [JsonPropertyName("workshop_path")]
    public string WorkshopPath { get; set; } = "";

    [JsonPropertyName("decomp_path")]
    public string? DecompPath { get; set; }

    [JsonPropertyName("exe_relative_path")]
    public string? ExeRelativePath { get; set; }

    [JsonPropertyName("use_hardlinks")]
    public bool UseHardlinks { get; set; }

    [JsonPropertyName("changed_files")]
    public int ChangedFiles { get; set; }

    [JsonPropertyName("snapshot_count")]
    public int SnapshotCount { get; set; }

    [JsonPropertyName("last_snapshot_utc")]
    public string? LastSnapshotUtc { get; set; }

    [JsonPropertyName("community_port_id")]
    public string? CommunityPortId { get; set; }

    [JsonPropertyName("mod_approach")]
    public string? ModApproach { get; set; }

    [JsonPropertyName("upstream_port_url")]
    public string? UpstreamPortUrl { get; set; }

    [JsonPropertyName("port_source_path")]
    public string? PortSourcePath { get; set; }

    [JsonPropertyName("reference_sdk_path")]
    public string? ReferenceSdkPath { get; set; }

    [JsonPropertyName("mod_contract_path")]
    public string? ModContractPath { get; set; }
}

public sealed class ModSdkContract
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("port_name")]
    public string PortName { get; set; } = "";

    [JsonPropertyName("upstream_url")]
    public string? UpstreamUrl { get; set; }

    [JsonPropertyName("mod_id")]
    public string ModId { get; set; } = "";

    [JsonPropertyName("mod_root_in_game")]
    public string ModRootInGame { get; set; } = "mods";

    [JsonPropertyName("package_format")]
    public string PackageFormat { get; set; } = "zip";

    [JsonPropertyName("package_extension")]
    public string PackageExtension { get; set; } = ".zip";

    [JsonPropertyName("include_mod_root_folder")]
    public bool IncludeModRootFolder { get; set; } = true;

    [JsonPropertyName("required_files")]
    public List<string> RequiredFiles { get; set; } = [];

    [JsonPropertyName("allowed_extensions")]
    public List<string> AllowedExtensions { get; set; } = [];

    [JsonPropertyName("build_command")]
    public string? BuildCommand { get; set; }

    [JsonPropertyName("sdk_docs_paths")]
    public List<string> SdkDocsPaths { get; set; } = [];

    [JsonPropertyName("notes")]
    public string? Notes { get; set; }
}

public sealed class ModContractValidationResult
{
    public bool IsValid { get; set; }
    public List<string> Errors { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
    public List<string> MatchedFiles { get; set; } = [];
    public List<string> MissingRequiredFiles { get; set; } = [];
    public List<string> OutOfScopeFiles { get; set; } = [];
}

public sealed class CommunityPortEntry
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Platform { get; set; } = PlatformIds.Pc;
    public string InstallPath { get; set; } = "";
    public string? SourceRepoPath { get; set; }
    public string? UpstreamUrl { get; set; }
    public string? ExeRelativePath { get; set; }
    public string PortTier { get; set; } = CommunityPortTierIds.OfficialSdk;
    public string? RecompEngine { get; set; }
    public string? ModLoadDirectory { get; set; }
    public string? AttachedDecompPath { get; set; }
    public ModSdkContract? DefaultContract { get; set; }
    public string? AddedAtUtc { get; set; }
    public string? UpdatedAtUtc { get; set; }
}

public sealed class CommunityPortInspection
{
    public string RootPath { get; set; } = "";
    public string SuggestedTitle { get; set; } = "";
    public string SuggestedPlatform { get; set; } = PlatformIds.Pc;
    public string SuggestedTier { get; set; } = CommunityPortTierIds.BareRecomp;
    public string? DetectedEngine { get; set; }
    public string? DetectedUpstreamUrl { get; set; }
    public string? DetectedExeRelative { get; set; }
    public string? DetectedModLoadDir { get; set; }
    public string? DetectedSourceRepoPath { get; set; }
    public string? MatchedDecompPath { get; set; }
    public string? MatchedDecompLabel { get; set; }
    public ModSdkContract? DefaultContract { get; set; }
    public List<string> Notes { get; set; } = [];
}

public sealed class AiCommunityPortEntry
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("platform")]
    public string Platform { get; set; } = "";

    [JsonPropertyName("install_path")]
    public string InstallPath { get; set; } = "";

    [JsonPropertyName("source_repo_path")]
    public string? SourceRepoPath { get; set; }

    [JsonPropertyName("upstream_url")]
    public string? UpstreamUrl { get; set; }

    [JsonPropertyName("exe_relative_path")]
    public string? ExeRelativePath { get; set; }

    [JsonPropertyName("port_tier")]
    public string PortTier { get; set; } = "";

    [JsonPropertyName("recomp_engine")]
    public string? RecompEngine { get; set; }

    [JsonPropertyName("mod_load_directory")]
    public string? ModLoadDirectory { get; set; }

    [JsonPropertyName("attached_decomp_path")]
    public string? AttachedDecompPath { get; set; }
}
