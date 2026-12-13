namespace DecompObserver.Models;

/// <summary>
/// Read-only appraisal snapshot gathered from a vanilla reference repository (decomp or PC port).
/// </summary>
public sealed class ReferenceAppraisalReport
{
    public string Title { get; set; } = "";
    public string RawFolderName { get; set; } = "";
    public string Platform { get; set; } = "multi";
    public string Category { get; set; } = "decomp";
    public string MaterialType { get; set; } = "Reference codebase";
    public string Path { get; set; } = "";
    public string? UpstreamUrl { get; set; }
    public string ReadmeSummary { get; set; } = "";
    public bool IsLinkedExternal { get; set; }
    public bool IsMissing { get; set; }

    public long TotalSizeBytes { get; set; }
    public int TotalFileCount { get; set; }
    public int SourceFileCount { get; set; }
    public int CFileCount { get; set; }
    public int CppFileCount { get; set; }
    public int HeaderFileCount { get; set; }
    public int AsmFileCount { get; set; }
    public int ShaderFileCount { get; set; }
    public int ScriptFileCount { get; set; }
    public int DocFileCount { get; set; }
    public int StructCount { get; set; }
    public int NamedSymbolCount { get; set; }

    public bool HasProgressData { get; set; }
    public string ProgressSourceLabel { get; set; } = "";
    public double? MatchedCodePercent { get; set; }
    public int? MatchedFunctions { get; set; }
    public int? TotalFunctions { get; set; }
    public int? CompleteUnits { get; set; }
    public int? TotalUnits { get; set; }
    public long? MatchedBytes { get; set; }
    public long? TotalBytes { get; set; }
    public double? MatchedDataPercent { get; set; }
    public string? ProgressGeneratedDate { get; set; }

    public List<ReferenceProgressBand> ProgressCategories { get; set; } = [];
    public List<ReferenceProgressBand> ModuleBreakdown { get; set; } = [];
    public List<ReferenceSectionStat> SectionBreakdown { get; set; } = [];
    public List<ReferenceKeyValue> ReadabilityStats { get; set; } = [];

    public List<string> BuildTools { get; set; } = [];
    public List<string> DetectedLibraries { get; set; } = [];
    public List<string> TargetVersions { get; set; } = [];

    public List<ReferenceDirectoryStat> TopDirectories { get; set; } = [];
    public List<ReferenceDocEntry> NotableDocs { get; set; } = [];

    public PortBoilerplateReport? PortAuditReport { get; set; }
    public List<ReferenceKeyValue> PortArchitectureHighlights { get; set; } = [];
}

public sealed record ReferenceProgressBand(string Name, double Percent, string Detail);

public sealed record ReferenceSectionStat(string Name, long MatchedBytes, long TotalBytes);

public sealed record ReferenceDirectoryStat(string Path, int SourceFiles, int TotalFiles, long SizeBytes, string Breakdown);

public sealed record ReferenceDocEntry(string RelativePath, long SizeBytes);

public sealed record ReferenceKeyValue(string Key, string Value);
