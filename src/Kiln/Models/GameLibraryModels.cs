using System.Text.Json.Serialization;
using DecompObserver.Services;
using DecompObserver.Views;

namespace DecompObserver.Models;

public enum GameWorkStatus
{
    Working,
    Finished,
    Untouched
}

public sealed class GameMetadataRecord
{
    public string GameKey { get; set; } = "";
    public string? DisplayTitle { get; set; }
    public int? SteamGridDbGameId { get; set; }
    public string? CoverFileName { get; set; }
    public string? HeroFileName { get; set; }
    public bool CoverIsCustom { get; set; }
    public bool MetadataIsCustom { get; set; }
    public bool SuppressAutoScrape { get; set; }
    public string? ReleaseDate { get; set; }
    public string? ReleaseYear { get; set; }
    public string? Developer { get; set; }
    public string? Publisher { get; set; }
    public string? Genre { get; set; }
    public string? PlatformLabel { get; set; }
    public string? Summary { get; set; }
    public string? Notes { get; set; }
    public string? WikipediaUrl { get; set; }
    public string? CustomCardLabel { get; set; }
    public string? PcSourceFormat { get; set; } // "iso" | "folder" | "both" (PC games only)
    public string? LastScrapedUtc { get; set; }
}

public sealed class GameMetadataStore
{
    public int SchemaVersion { get; set; } = 1;
    public Dictionary<string, GameMetadataRecord> Games { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class UnifiedGameEntry
{
    public string GameKey { get; set; } = "";
    public string RawTitle { get; set; } = "";
    public string Platform { get; set; } = PlatformIds.Ps2;
    public ResolvedProjectRecord? Project { get; set; }
    public GameCanvasSnapshot? Snapshot { get; set; }
    public CommunityPortEntry? CommunityPort { get; set; }
    public List<ModProjectEntry> Mods { get; set; } = [];
    public GameMetadataRecord? Metadata { get; set; }
    public string? CoverImagePath { get; set; }
    public string? HeroImagePath { get; set; }
    public ReferenceLibraryEntry? SourceLeakReference { get; set; }
    public ReferenceLibraryEntry? ByteMatchReference { get; set; }
    public ReferenceLibraryEntry? PcPortReference { get; set; }
    public PublishedRepoInfo? PublishedRepo { get; set; }
    public string? ExternalPcPortName { get; set; }

    [JsonIgnore]
    public bool HasSourceLeakReference => SourceLeakReference is not null;

    [JsonIgnore]
    public bool HasByteMatchReference => ByteMatchReference is not null;

    [JsonIgnore]
    public bool IsPublishedOnGitHub => PublishedRepo is not null && !string.IsNullOrWhiteSpace(PublishedRepo.RepoUrl);

    [JsonIgnore]
    public bool IsPlayableOnGitHub => IsPublishedOnGitHub && PublishedRepo?.IsPlayable == true;

    [JsonIgnore]
    public bool HasExternalPcPort => !string.IsNullOrWhiteSpace(ExternalPcPortName);

    [JsonIgnore]
    public string DisplayTitle
        => !string.IsNullOrWhiteSpace(Metadata?.DisplayTitle)
            ? Metadata.DisplayTitle.Trim()
            : GameLibraryService.CleanDisplayTitle(RawTitle);

    [JsonIgnore]
    public bool HasCoverImage
        => !string.IsNullOrWhiteSpace(CoverImagePath) && File.Exists(CoverImagePath);

    [JsonIgnore]
    public bool HasHeroImage
        => !string.IsNullOrWhiteSpace(HeroImagePath) && File.Exists(HeroImagePath);

    [JsonIgnore]
    public bool HasDecomp => Snapshot is not null || HasByteMatchReference;

    [JsonIgnore]
    public double DecompPercent
        => Snapshot is not null
            ? HomeWorkspaceView.GetDecompReadyInfo(Snapshot).Percent
            : (HasByteMatchReference ? 100.0 : 0.0);

    [JsonIgnore]
    public bool DecompComplete
        => (Snapshot is not null && HomeWorkspaceView.IsDecompComplete(Snapshot))
            || (Snapshot is null && HasByteMatchReference);

    [JsonIgnore]
    public bool HasPcPort
        => (Snapshot is not null && HomeWorkspaceView.IsInPcPortsList(Platform, Snapshot))
            || CommunityPort is not null
            || (Snapshot is null && HasExternalPcPort);

    [JsonIgnore]
    public double PcPortPercent
        => Snapshot is not null
            ? HomeWorkspaceView.GetPcPortInfo(Platform, Snapshot).Percent
            : (CommunityPort is not null || HasExternalPcPort ? 100.0 : 0.0);

    [JsonIgnore]
    public bool PcPortComplete
        => (Snapshot is not null && HomeWorkspaceView.IsPcPortComplete(Platform, Snapshot))
            || CommunityPort is not null
            || (Snapshot is null && HasExternalPcPort);

    [JsonIgnore]
    public bool IsNativePc
        => string.Equals(Platform, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public string? CustomCardLabel
        => string.IsNullOrWhiteSpace(Metadata?.CustomCardLabel) ? null : Metadata.CustomCardLabel.Trim();

    [JsonIgnore]
    public bool HasCustomCardLabel => !string.IsNullOrWhiteSpace(CustomCardLabel);

    [JsonIgnore]
    public bool HasMods => Mods.Count > 0;

    [JsonIgnore]
    public GameWorkStatus WorkStatus
    {
        get
        {
            if (IsPlayableOnGitHub)
            {
                return GameWorkStatus.Finished;
            }
            if (IsPublishedOnGitHub)
            {
                return GameWorkStatus.Working;
            }
            return GameWorkStatus.Untouched;
        }
    }

    [JsonIgnore]
    public bool IsRomDisconnected => Snapshot?.IsRomDisconnected == true;

    [JsonIgnore]
    public bool NeedsCoverScrape
        => Metadata?.SuppressAutoScrape != true
            && !HasCoverImage
            && Metadata?.CoverIsCustom != true;

    [JsonIgnore]
    public bool NeedsMetadataScrape
        => Metadata?.SuppressAutoScrape != true
            && Metadata?.MetadataIsCustom != true
            && (string.IsNullOrWhiteSpace(Metadata?.Summary)
                || string.IsNullOrWhiteSpace(Metadata?.Developer)
                || string.IsNullOrWhiteSpace(Metadata?.ReleaseYear));
}

public sealed class PublishedRepoInfo
{
    public string GameKey { get; set; } = "";
    public string RawTitle { get; set; } = "";
    public string DisplayTitle { get; set; } = "";
    public string Platform { get; set; } = "";
    public string RepoName { get; set; } = "";
    public string RepoUrl { get; set; } = "";
    public string LocalPublishedDir { get; set; } = "";
    public bool HasDecompFolder { get; set; }
    public bool HasPcPortFolder { get; set; }
    public bool IsFork { get; set; }
    public bool IsPlayable { get; set; }
    public bool? BadgePlayable { get; set; }
    public bool? BadgeFinished { get; set; }
    public string? UpstreamUrl { get; set; }
    public string LastSyncedUtc { get; set; } = "";
}

public sealed record SteamGridDbGameCandidate(
    int Id,
    string Name,
    long? ReleaseDateUnix,
    bool Verified,
    List<string> Types);

public sealed record SteamGridDbArtworkItem(
    int Id,
    string Url,
    string ThumbUrl,
    int Width,
    int Height,
    string Style,
    int Score,
    string Mime,
    string AuthorName);

public sealed record ScrapedWikiMetadata(
    string? CanonicalTitle,
    string? Summary,
    string? Developer,
    string? Publisher,
    string? Genre,
    string? ReleaseDate,
    string? ReleaseYear,
    string? WikipediaUrl);

public sealed record GameScrapeProgress(
    int CurrentIndex,
    int TotalCount,
    string GameTitle,
    string Message);

public sealed record GameScrapeResult(
    string GameKey,
    bool Success,
    bool CoverDownloaded,
    bool HeroDownloaded,
    bool MetadataUpdated,
    string? ErrorMessage = null,
    string? SkippedReason = null);

public sealed record BulkScrapeSummary(
    int TotalGames,
    int CoversDownloaded,
    int HeroesDownloaded,
    int MetadataUpdated,
    int SkippedCount,
    int ErrorCount,
    string? FirstError = null,
    bool Cancelled = false,
    bool MissingApiKey = false);
