namespace DecompObserver.Models;

public static class PlatformIds
{
    public const string N64 = "n64";
    public const string Ps2 = "ps2";
    public const string Pc = "pc";
    public const string Ps1 = "ps1";
    public const string Saturn = "saturn";
    public const string Psp = "psp";
    public const string PsVita = "psvita";
    public const string WiiU = "wiiu";

    public static readonly string[] All = [N64, Ps1, Ps2, Saturn, Psp, PsVita, WiiU, Pc];
}

public sealed class MetricCard
{
    public string Title { get; set; } = "";
    public string Value { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string SecondarySubtitle { get; set; } = "";
    public double? Percent { get; set; }
    public string AccentHex { get; set; } = "#3B82F6";
}

public sealed class CategoryBar
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public double Percent { get; set; }
    public string PercentLabel { get; set; } = "0.0%";
    public string DetailLine { get; set; } = "";
    public string FillHex { get; set; } = "#10B981";
}

public sealed class ReadabilityRow
{
    public string Label { get; set; } = "";
    public string ValueLabel { get; set; } = "";
    public string Detail { get; set; } = "";
    public double? Percent { get; set; }
}

public sealed class DebtPill
{
    public string Label { get; set; } = "";
    public int Count { get; set; }
    public string DisplayText => $"{Count:N0} {Label}";
    public bool IsClean => Count == 0;
}

public sealed class StripItem
{
    public string Label { get; set; } = "";
    public string Value { get; set; } = "";
    public string AccentHex { get; set; } = "#94A3B8";
}

public sealed class StepDetailMetric
{
    public string Label { get; set; } = "";
    public string Value { get; set; } = "";
    public string Detail { get; set; } = "";
    public double? Percent { get; set; }
    public string AccentHex { get; set; } = "#38BDF8";
}

public sealed class PipelineStep
{
    public string StepNumber { get; set; } = "";
    public string Label { get; set; } = "";
    public string Value { get; set; } = "";
    public string Detail { get; set; } = "";
    public double Percent { get; set; }
    public string AccentHex { get; set; } = "#64748B";
    public string DetailKind { get; set; } = "intake";
    public string SummaryHeadline { get; set; } = "";
    public string SummaryNote { get; set; } = "";
    public List<StepDetailMetric> Metrics { get; set; } = [];
}

public sealed class UnitRow
{
    public string Name { get; set; } = "";
    public string Category { get; set; } = "game";
    public long SizeBytes { get; set; }
    public string SizeLabel { get; set; } = "";
    public double CodePct { get; set; }
    public string CodeLabel { get; set; } = "";
    public string FuncsLabel { get; set; } = "";
    public string NamedLabel { get; set; } = "";
    public string StatusLabel { get; set; } = "";
    public bool IsComplete { get; set; }
}

public sealed class PortCapabilityItem
{
    public string Category { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsWired { get; set; }
    public string Detail { get; set; } = "";
    public string NeedsWhat { get; set; } = "";
}

public sealed class PortBoilerplateReport
{
    public string GameTitle { get; set; } = "";
    public string PlatformLabel { get; set; } = "";
    public string PortName { get; set; } = "";
    public string? PortDir { get; set; }
    public string? SettingsJsonPath { get; set; }
    public string? MemcardDir { get; set; }
    public string? PortLogPath { get; set; }
    public string? ExePath { get; set; }
    public string? VanillaExePath { get; set; }
    public string? ModsManifestPath { get; set; }
    public int GameplayModCount { get; set; }
    public List<string> GameplayModNames { get; set; } = [];
    public string? LaunchArgs { get; set; }
    public int WiredCount { get; set; }
    public int TotalCount { get; set; }
    public double PortPercent => TotalCount > 0 ? Math.Round(100.0 * WiredCount / TotalCount, 1) : 0.0;
    public List<PortCapabilityItem> Capabilities { get; set; } = [];
}

public sealed class DecompAppraisalMetrics
{
    public bool IsExamined { get; set; }
    public long GameCodeBytes { get; set; }
    public long SdkCodeBytes { get; set; }
    public long LiftedCodeBytes { get; set; }
    public long GameFunctions { get; set; }
    public long SdkFunctions { get; set; }
    public long NamedFunctions { get; set; }
    public long LiftedFunctions { get; set; }
    public long ShadowVerifiedFunctions { get; set; }
    public long TraceOnlyFunctions { get; set; }
    public long StructsRecovered { get; set; }
    public long StructsTotal { get; set; }
    public long FieldsNamed { get; set; }
    public long FieldsTotal { get; set; }
    public long GlobalsNamed { get; set; }
    public long GlobalsTotal { get; set; }
    public int AuthoredFiles { get; set; }
    public int LintFindings { get; set; }
    public int PolishGatesPassed { get; set; }
    public int PolishGatesTotal { get; set; }
    public List<string> MiddlewareTags { get; set; } = [];

    public DecompAppraisalMetrics Clone() => new()
    {
        IsExamined = IsExamined,
        GameCodeBytes = GameCodeBytes,
        SdkCodeBytes = SdkCodeBytes,
        LiftedCodeBytes = LiftedCodeBytes,
        GameFunctions = GameFunctions,
        SdkFunctions = SdkFunctions,
        NamedFunctions = NamedFunctions,
        LiftedFunctions = LiftedFunctions,
        ShadowVerifiedFunctions = ShadowVerifiedFunctions,
        TraceOnlyFunctions = TraceOnlyFunctions,
        StructsRecovered = StructsRecovered,
        StructsTotal = StructsTotal,
        FieldsNamed = FieldsNamed,
        FieldsTotal = FieldsTotal,
        GlobalsNamed = GlobalsNamed,
        GlobalsTotal = GlobalsTotal,
        AuthoredFiles = AuthoredFiles,
        LintFindings = LintFindings,
        PolishGatesPassed = PolishGatesPassed,
        PolishGatesTotal = PolishGatesTotal,
        MiddlewareTags = MiddlewareTags.ToList()
    };
}

public sealed class GameCanvasSnapshot
{
    public string PlatformId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public long TotalCodeBytes { get; set; }
    public bool IsCodeSizeEstimated { get; set; }
    public string? CodeSizeEstimateNote { get; set; }
    public DecompAppraisalMetrics? Appraisal { get; set; }
    public string StatusBadge { get; set; } = "";
    public string StatusAccentHex { get; set; } = "#3B82F6";
    public string DataSourceNote { get; set; } = "";
    public string? GameDir { get; set; }
    public string? DecompDir { get; set; }
    public string? RecompDir { get; set; }
    public string? ManifestPath { get; set; }
    public string? ProjectSource { get; set; }
    public bool IsRomDisconnected { get; set; }
    public bool IsRomCopied { get; set; }
    public string? RomFilePath { get; set; }
    public string? RomSourceFolder { get; set; }
    public string? PcInstallDir { get; set; }
    public string? SemanticDir { get; set; }
    public string? PcPortDir { get; set; }
    public string? ActionTag { get; set; }
    public string? ActionLabel { get; set; }
    public string DropdownPctLabel { get; set; } = "";
    public string DropdownPctHex { get; set; } = "#94A3B8";
    public string PrimaryPctLabel { get; set; } = "";
    public string PrimaryPctHex { get; set; } = "#94A3B8";
    public string SecondaryPctLabel { get; set; } = "";
    public string SecondaryPctHex { get; set; } = "#94A3B8";
    public PortBoilerplateReport? PortReport { get; set; }

    public List<StripItem> PlatformStrip { get; set; } = [];
    public List<PipelineStep> PipelineSteps { get; set; } = [];
    public List<MetricCard> HeroCards { get; set; } = [];
    public List<CategoryBar> Categories { get; set; } = [];
    public List<ReadabilityRow> ReadabilityRows { get; set; } = [];
    public List<DebtPill> DebtPills { get; set; } = [];
    public List<UnitRow> Units { get; set; } = [];
}

public sealed class ObserverStateFile
{
    public string? updatedAt { get; set; }
    public string? activePlatform { get; set; }
    public string? activeGame { get; set; }
    public string? liveStatus { get; set; }
    public bool bringToFront { get; set; }
}

public sealed class ObserverUiMemory
{
    public string? ActivePlatform { get; set; }
    public string? ActiveGame { get; set; }
    public string? ActiveView { get; set; }
    public string? ActiveProjectsSubTab { get; set; }
    public string? ActiveReferenceSubTab { get; set; }
    public bool SidebarCollapsed { get; set; }
    public Dictionary<string, string> LastGameByPlatform { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int? WindowX { get; set; }
    public int? WindowY { get; set; }
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public string? SavedAtUtc { get; set; }
}
