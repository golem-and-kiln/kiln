using System.Text.Json;
using DecompObserver.Models;
using DecompObserver.Services;

namespace DecompObserver.Platforms;

/// <summary>
/// Shared provider base for additional console platforms (Saturn, PSP, PS Vita, Wii U).
/// Reads decomp/docs/progress/summary.json when present; otherwise returns an honest 0% intake snapshot.
/// </summary>
public abstract class StandardConsolePlatformProvider : ConsoleBoilerplateProvider
{
    protected abstract string HubFolderName { get; }
    protected abstract string ArchitectureLabel { get; }
    protected abstract string BootArtifactLabel { get; }
    protected abstract string PipelineSummaryNote { get; }

    public override IReadOnlyList<GameCanvasSnapshot> ScanGames(string hubRoot)
    {
        var results = new List<GameCanvasSnapshot>();
        string gamesDir = Path.Combine(hubRoot, HubFolderName, "games");
        if (!Directory.Exists(gamesDir))
        {
            return results;
        }

        foreach (string gameDir in Directory.GetDirectories(gamesDir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            string title = Path.GetFileName(gameDir);
            results.Add(ScanGameDirectory(title, gameDir));
        }

        return results;
    }

    public override GameCanvasSnapshot ScanGameDirectory(string title, string gameDir, ProjectSlotMap? slotOverrides = null)
    {
        string decompDir = ResolveOverrideDir(gameDir, slotOverrides?.Decomp)
            ?? (Directory.Exists(Path.Combine(gameDir, "decomp"))
                ? Path.Combine(gameDir, "decomp")
                : Path.Combine(gameDir, "decompiled"));
        string portDir = ResolveOverrideDir(gameDir, slotOverrides?.Port) ?? Path.Combine(gameDir, "native_port");
        string? progressOverride = ResolveOverrideFile(gameDir, slotOverrides?.Progress);

        string? summaryPath = progressOverride ?? new[]
        {
            Path.Combine(decompDir, "docs", "progress", "summary.json"),
            Path.Combine(gameDir, "decomp", "docs", "progress", "summary.json"),
            Path.Combine(gameDir, "decompiled", "docs", "progress", "summary.json")
        }.FirstOrDefault(File.Exists);

        if (summaryPath is not null)
        {
            GameCanvasSnapshot? fromSummary = TryBuildFromSummary(title, gameDir, decompDir, portDir, summaryPath);
            if (fromSummary is not null)
            {
                return fromSummary;
            }
        }

        string srcDir = Path.Combine(decompDir, "src");
        int cCount = Directory.Exists(srcDir)
            ? Directory.EnumerateFiles(srcDir, "*.c", SearchOption.AllDirectories).Count()
            : 0;
        long cBytes = Directory.Exists(srcDir)
            ? Directory.EnumerateFiles(srcDir, "*.c", SearchOption.AllDirectories).Sum(SafeLen)
            : 0;
        string? mainExe = PortBoilerplateAuditor.FindLaunchableExecutable(portDir);
        bool hasPort = Directory.Exists(portDir)
            && (File.Exists(Path.Combine(portDir, "CMakeLists.txt")) || mainExe is not null);
        PortBoilerplateReport? portReport = hasPort
            ? PortBoilerplateAuditor.AuditGenericConsolePort(title, DisplayName, portDir)
            : null;

        return new GameCanvasSnapshot
        {
            PlatformId = Id,
            Title = title,
            GameDir = gameDir,
            DecompDir = Directory.Exists(decompDir) ? decompDir : gameDir,
            Subtitle = $"{BootArtifactLabel} · {ArchitectureLabel}",
            TotalCodeBytes = cBytes,
            Appraisal = new DecompAppraisalMetrics
            {
                IsExamined = cCount > 0,
                GameCodeBytes = cBytes,
                AuthoredFiles = cCount
            },
            StatusBadge = hasPort ? "0.0% SEMANTIC · PORT STAGED" : "0.0% SEMANTIC",
            StatusAccentHex = hasPort ? "#38BDF8" : "#64748B",
            DataSourceNote = $"{DisplayName} ROM intake (pending Stage 0 bootstrap)",
            DropdownPctLabel = "0.0% Semantic",
            DropdownPctHex = "#64748B",
            PrimaryPctLabel = "0.0% Semantic",
            PrimaryPctHex = "#64748B",
            SecondaryPctLabel = hasPort ? (mainExe is not null ? "Port ready" : "Port staged") : "",
            SecondaryPctHex = hasPort ? "#38BDF8" : "#64748B",
            PortReport = portReport,
            PlatformStrip =
            [
                new() { Label = "PLATFORM", Value = DisplayName, AccentHex = AccentHex },
                new() { Label = "CPU / ARCH", Value = ArchitectureLabel, AccentHex = "#CBD5E1" },
                new() { Label = "FORMAT", Value = BootArtifactLabel, AccentHex = "#94A3B8" },
                new() { Label = "PC PORT", Value = hasPort ? (mainExe is not null ? "Ready" : "Staged") : "None", AccentHex = hasPort ? "#38BDF8" : "#64748B" }
            ],
            PipelineSteps =
            [
                Step("0", "Intake & HAL", cCount > 0 ? 100.0 : 0.0,
                    cCount > 0 ? "100%" : "0%",
                    cCount > 0 ? $"{cCount:N0} .c files" : "ROM connected",
                    detailKind: "intake",
                    summaryHeadline: $"{DisplayName} · {ArchitectureLabel} · {BootArtifactLabel}",
                    summaryNote: PipelineSummaryNote,
                    metrics:
                    [
                        Metric("Platform", DisplayName, ArchitectureLabel, null, AccentHex),
                        Metric("Media", BootArtifactLabel, "Read-only ROM connected", null, "#94A3B8"),
                        Metric("Authored Source", $"{cCount:N0} .c", cBytes > 0 ? FormatBytes(cBytes) : "Not bootstrapped yet", cCount > 0 ? 100.0 : 0.0)
                    ]),
                Step("1", "Symbols & SDK", 0.0, "0.0%", "Not started",
                    detailKind: "symbols",
                    summaryHeadline: "Pending symbol discovery",
                    summaryNote: "Bootstrap the binary and map SDK routines before lifting."),
                Step("2", "Types & Structs", 0.0, "0.0%", "Not started",
                    detailKind: "types",
                    summaryHeadline: "Pending struct skeleton",
                    summaryNote: "Define canonical game structs in include/types/ before lifting."),
                Step("3", "Clean C", 0.0, "0.0%", cCount > 0 ? $"{cCount:N0} C files" : "Not started",
                    detailKind: "clean_c",
                    summaryHeadline: cCount > 0 ? $"{cCount:N0} C files staged" : "Pending clean C99 lifting",
                    summaryNote: "Human-readable, idiomatic C99 lifted by subsystem."),
                Step("4", "Oracle Verify", 0.0, "0.0%", "Not started",
                    detailKind: "verify",
                    summaryHeadline: "Pending oracle verification",
                    summaryNote: "Shadow-verify lifted routines against the target binary."),
                BuildStage5DecompReadyStep(null, gameDir, title)
            ],
            HeroCards =
            [
                new()
                {
                    Title = "Symbols & Quarantine",
                    Value = "0.0%",
                    Subtitle = "Not bootstrapped yet",
                    SecondarySubtitle = $"{DisplayName} · {ArchitectureLabel}",
                    Percent = 0.0,
                    AccentHex = "#64748B"
                },
                new()
                {
                    Title = "Semantic Decomp",
                    Value = "0.0%",
                    Subtitle = $"{cCount:N0} .c files",
                    SecondarySubtitle = FormatBytes(cBytes),
                    Percent = 0.0,
                    AccentHex = "#64748B"
                },
                new()
                {
                    Title = "PC Port Ready",
                    Value = hasPort && mainExe is not null ? "100%" : "0.0%",
                    Subtitle = hasPort ? (mainExe is not null ? "Port ready" : "Port staged") : "Not initialized",
                    SecondarySubtitle = hasPort
                        ? (mainExe is not null ? Path.GetFileName(mainExe) : "CMakeLists.txt detected")
                        : "Pending decomp bootstrap",
                    Percent = hasPort && mainExe is not null ? 100.0 : 0.0,
                    AccentHex = hasPort && mainExe is not null ? "#3B82F6" : "#64748B"
                }
            ],
            Categories = []
        };
    }

    private GameCanvasSnapshot? TryBuildFromSummary(
        string title,
        string gameDir,
        string decompDir,
        string portDir,
        string summaryPath)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(summaryPath));
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("measures", out JsonElement m))
            {
                return null;
            }

            long totalCode = ReadLong(m, "total_code");
            long matchedCode = ReadLong(m, "semantic_verified_code", ReadLong(m, "matched_code"));
            long totalFuncs = ReadLong(m, "total_functions");
            long studioTotalFuncs = ResolveStudioTotalFuncs(root, totalFuncs);
            if (totalFuncs <= 0) totalFuncs = studioTotalFuncs;
            (long sdkCodeBytes, long sdkFuncs) = ExtractCategoryMeasures(root, "sce", "libultra", "sdk");
            (long engCodeBytes, long engFuncs) = ExtractCategoryMeasures(root, "engine", "middleware");
            long totalQuarantinedFuncs = sdkFuncs + engFuncs;
            long totalQuarantinedBytes = sdkCodeBytes + engCodeBytes;
            if (totalQuarantinedFuncs <= 0 && totalFuncs > studioTotalFuncs)
            {
                totalQuarantinedFuncs = totalFuncs - studioTotalFuncs;
            }
            long matchedFuncs = Math.Min(
                ReadLong(m, "semantic_verified_functions", ReadLong(m, "matched_functions")),
                Math.Max(studioTotalFuncs, 0));
            long namedFuncs = Math.Min(ReadLong(m, "named_functions"), Math.Max(totalFuncs, 0));
            double verifiedPct = totalCode > 0
                ? HonestPct(matchedCode, totalCode)
                : HonestPct(matchedFuncs, Math.Max(studioTotalFuncs, 1));
            double mapPct = HonestPct(namedFuncs, Math.Max(totalFuncs, 1));
            (int gatesPassed, int gatesTotal) = ReadPolishGates(root);
            string? mainExe = PortBoilerplateAuditor.FindLaunchableExecutable(portDir);
            bool hasPort = Directory.Exists(portDir)
                && (File.Exists(Path.Combine(portDir, "CMakeLists.txt")) || mainExe is not null);
            PortBoilerplateReport? portReport = hasPort
                ? PortBoilerplateAuditor.AuditGenericConsolePort(title, DisplayName, portDir)
                : null;

            return new GameCanvasSnapshot
            {
                PlatformId = Id,
                Title = title,
                GameDir = gameDir,
                DecompDir = Directory.Exists(decompDir) ? decompDir : gameDir,
                Subtitle = $"{BootArtifactLabel} · {ArchitectureLabel}",
                TotalCodeBytes = totalCode,
                Appraisal = new DecompAppraisalMetrics
                {
                    IsExamined = true,
                    GameCodeBytes = totalCode,
                    GameFunctions = studioTotalFuncs,
                    SdkFunctions = totalQuarantinedFuncs,
                    SdkCodeBytes = totalQuarantinedBytes,
                    LiftedCodeBytes = matchedCode,
                    NamedFunctions = namedFuncs,
                    LiftedFunctions = matchedFuncs
                },
                StatusBadge = $"{verifiedPct:0.0}% SEMANTIC",
                StatusAccentHex = StageColor(verifiedPct),
                DataSourceNote = "summary.json live scan",
                DropdownPctLabel = $"{verifiedPct:0.0}% Semantic",
                DropdownPctHex = StageColor(verifiedPct),
                PrimaryPctLabel = $"{verifiedPct:0.0}% Semantic",
                PrimaryPctHex = StageColor(verifiedPct),
                SecondaryPctLabel = hasPort ? (mainExe is not null ? "Port ready" : "Port staged") : "",
                SecondaryPctHex = hasPort ? "#38BDF8" : "#64748B",
                PortReport = portReport,
                PlatformStrip =
                [
                    new() { Label = "PLATFORM", Value = DisplayName, AccentHex = AccentHex },
                    new() { Label = "CPU / ARCH", Value = ArchitectureLabel, AccentHex = "#CBD5E1" },
                    new() { Label = "POLISH", Value = gatesTotal > 0 ? $"{gatesPassed}/{gatesTotal}" : "Pending", AccentHex = gatesTotal > 0 && gatesPassed == gatesTotal ? "#10B981" : "#94A3B8" },
                    new() { Label = "PC PORT", Value = hasPort ? (mainExe is not null ? "Ready" : "Staged") : "None", AccentHex = hasPort ? "#38BDF8" : "#64748B" }
                ],
                PipelineSteps =
                [
                    Step("0", "Intake & HAL", 100.0, "100%", "summary.json",
                        detailKind: "intake",
                        summaryHeadline: $"{DisplayName} · {ArchitectureLabel}",
                        summaryNote: PipelineSummaryNote,
                        metrics: totalQuarantinedBytes > 0
                            ? [
                                Metric("Platform", DisplayName, ArchitectureLabel, null, AccentHex),
                                Metric("Studio Target", FormatBytes(totalCode), $"{studioTotalFuncs:N0} gameplay fns", null, "#22C55E"),
                                Metric("Quarantined", FormatBytes(totalQuarantinedBytes), $"{totalQuarantinedFuncs:N0} engine/middleware/SDK fns", null, "#F59E0B"),
                                Metric("Total Binary", FormatBytes(totalCode + totalQuarantinedBytes), $"{totalFuncs:N0} total fns", null, "#94A3B8")
                            ]
                            : [
                                Metric("Platform", DisplayName, ArchitectureLabel, null, AccentHex),
                                Metric("Studio Target", FormatBytes(totalCode), $"{studioTotalFuncs:N0} functions", null, "#22C55E")
                            ]),
                    Step("1", "Symbols & SDK", mapPct, $"{mapPct:0.0}%",
                        engFuncs > 0
                            ? $"{namedFuncs:N0}/{totalFuncs:N0} · {totalQuarantinedFuncs:N0} Q"
                            : (sdkFuncs > 0 ? $"{namedFuncs:N0}/{totalFuncs:N0} · {sdkFuncs:N0} SDK" : $"{namedFuncs:N0}/{totalFuncs:N0} fns"),
                        detailKind: "symbols",
                        summaryHeadline: engFuncs > 0
                            ? $"{namedFuncs:N0} / {totalFuncs:N0} symbols named ({sdkFuncs:N0} SDK + {engFuncs:N0} engine/middleware quarantined)"
                            : (sdkFuncs > 0
                                ? $"{namedFuncs:N0} / {totalFuncs:N0} symbols named ({sdkFuncs:N0} SDK quarantined)"
                                : $"{namedFuncs:N0} / {totalFuncs:N0} symbols named")),
                    Step("2", "Types & Structs", 0.0, "0.0%", "See summary.json", detailKind: "types"),
                    Step("3", "Clean C", verifiedPct, $"{verifiedPct:0.0}%", $"{matchedFuncs:N0}/{studioTotalFuncs:N0} fns", detailKind: "clean_c"),
                    Step("4", "Oracle Verify", verifiedPct, $"{verifiedPct:0.0}%", FormatBytes(matchedCode), detailKind: "verify"),
                    BuildStage5DecompReadyStep(root, gameDir, title)
                ],
                HeroCards =
                [
                    new()
                    {
                        Title = "Symbols & Quarantine",
                        Value = $"{mapPct:0.0}%",
                        Subtitle = $"{namedFuncs:N0} / {totalFuncs:N0} symbols named",
                        SecondarySubtitle = engFuncs > 0
                            ? $"{totalQuarantinedFuncs:N0} quarantined ({FormatBytes(totalQuarantinedBytes)})"
                            : (sdkFuncs > 0 ? $"{sdkFuncs:N0} SDK quarantined" : $"{DisplayName} · {ArchitectureLabel}"),
                        Percent = mapPct,
                        AccentHex = StageColor(mapPct)
                    },
                    new()
                    {
                        Title = "Semantic Decomp",
                        Value = $"{verifiedPct:0.0}%",
                        Subtitle = $"{matchedFuncs:N0} / {studioTotalFuncs:N0} verified fns",
                        SecondarySubtitle = FormatBytes(matchedCode),
                        Percent = verifiedPct,
                        AccentHex = StageColor(verifiedPct)
                    },
                    new()
                    {
                        Title = "PC Port Ready",
                        Value = hasPort && mainExe is not null ? "100%" : "0.0%",
                        Subtitle = hasPort ? (mainExe is not null ? "Port ready" : "Port staged") : "Not initialized",
                        SecondarySubtitle = hasPort
                            ? (mainExe is not null ? Path.GetFileName(mainExe) : "CMakeLists.txt detected")
                            : "Pending decomp completion",
                        Percent = hasPort && mainExe is not null ? 100.0 : 0.0,
                        AccentHex = hasPort && mainExe is not null ? "#3B82F6" : "#64748B"
                    }
                ],
                Categories = []
            };
        }
        catch
        {
            return null;
        }
    }

    private static long ReadLong(JsonElement el, string prop, long fallback = 0)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out JsonElement v) && v.TryGetInt64(out long n) ? n : fallback;

    private static long SafeLen(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }
}

public sealed class SaturnPlatformProvider : StandardConsolePlatformProvider
{
    public override string Id => PlatformIds.Saturn;
    public override string DisplayName => "Saturn";
    public override string ShortBadge => "SAT · SH-2";
    public override string AccentHex => "#F59E0B";
    protected override string HubFolderName => "Sega Saturn";
    protected override string ArchitectureLabel => "Dual SH-2 · Big-Endian";
    protected override string BootArtifactLabel => "CHD / BIN+CUE";
    protected override string PipelineSummaryNote => "Sega Saturn disc image intake (SH-2 master/slave, VDP1/VDP2).";
}

public sealed class PspPlatformProvider : StandardConsolePlatformProvider
{
    public override string Id => PlatformIds.Psp;
    public override string DisplayName => "PSP";
    public override string ShortBadge => "PSP · Allegrex";
    public override string AccentHex => "#06B6D4";
    protected override string HubFolderName => "PlayStation Portable";
    protected override string ArchitectureLabel => "MIPS Allegrex";
    protected override string BootArtifactLabel => "CSO / ISO / PBP";
    protected override string PipelineSummaryNote => "PlayStation Portable disc image intake (EBOOT.BIN / PRX modules).";
}

public sealed class PsVitaPlatformProvider : StandardConsolePlatformProvider
{
    public override string Id => PlatformIds.PsVita;
    public override string DisplayName => "PS Vita";
    public override string ShortBadge => "VITA · ARMv7";
    public override string AccentHex => "#EC4899";
    protected override string HubFolderName => "PlayStation Vita";
    protected override string ArchitectureLabel => "ARM Cortex-A9";
    protected override string BootArtifactLabel => "ZIP / VPK";
    protected override string PipelineSummaryNote => "PlayStation Vita package intake (eboot.bin / SELF modules).";
}

public sealed class WiiUPlatformProvider : StandardConsolePlatformProvider
{
    public override string Id => PlatformIds.WiiU;
    public override string DisplayName => "Wii U";
    public override string ShortBadge => "WIIU · Espresso";
    public override string AccentHex => "#0EA5E9";
    protected override string HubFolderName => "Wii U";
    protected override string ArchitectureLabel => "PowerPC Espresso";
    protected override string BootArtifactLabel => "WUA / WUX / WUD";
    protected override string PipelineSummaryNote => "Wii U archive intake (RPX / RPL Cafe OS modules).";
}
