using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using DecompObserver.Models;
using DecompObserver.Services;
using DecompObserver.Views;

namespace DecompObserver.Platforms;

public sealed class PcPlatformProvider : ConsoleBoilerplateProvider
{
    private static readonly Regex PairRatioRegex = new(@"^\s*(\d+)\s*/\s*(\d+)\s*\(([0-9.]+)%\)", RegexOptions.Compiled);

    public override string Id => PlatformIds.Pc;
    public override string DisplayName => "PC";
    public override string ShortBadge => "PC · x86 Win32";
    public override string AccentHex => "#22C55E";

    public override Control CreatePlatformView(Action<string, GameCanvasSnapshot> onAction)
        => new PcPlatformView();

    public override void BindSnapshot(Control view, GameCanvasSnapshot snapshot)
    {
        if (view is PcPlatformView pcView)
        {
            pcView.Bind(snapshot);
        }
        else
        {
            base.BindSnapshot(view, snapshot);
        }
    }

    public override IReadOnlyList<GameCanvasSnapshot> ScanGames(string hubRoot)
    {
        var results = new List<GameCanvasSnapshot>();
        string pcRoot = Path.Combine(hubRoot, "PC Games");
        string legacyGamesDir = Path.Combine(pcRoot, "training_data", "games");
        string vaultGamesDir = Path.Combine(ToolchainManagerService.ResolveGolemRoot(), "vault", "pc", "games");
        string? gamesDir = Directory.Exists(legacyGamesDir)
            ? legacyGamesDir
            : (Directory.Exists(vaultGamesDir) ? vaultGamesDir : null);
        if (gamesDir is null)
        {
            return results;
        }

        string manifestPath = File.Exists(Path.Combine(pcRoot, "CORPUS_MANIFEST.json"))
            ? Path.Combine(pcRoot, "CORPUS_MANIFEST.json")
            : Path.Combine(ToolchainManagerService.ResolveGolemRoot(), "vault", "pc", "CORPUS_MANIFEST.json");
        var manifestMeta = LoadManifestMeta(manifestPath);

        foreach (string gameDir in Directory.GetDirectories(gamesDir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            string title = Path.GetFileName(gameDir);
            manifestMeta.TryGetValue(title.ToLowerInvariant(), out var meta);
            GameCanvasSnapshot snap = ScanSinglePcGame(title, gameDir, meta);
            snap.GameDir = gameDir;
            snap.DecompDir ??= Directory.Exists(Path.Combine(gameDir, "decompiled")) ? Path.Combine(gameDir, "decompiled") : gameDir;
            results.Add(snap);
        }

        return results;
    }

    public override GameCanvasSnapshot ScanGameDirectory(string title, string gameDir, ProjectSlotMap? slotOverrides = null)
    {
        string? decompOverride = ResolveOverrideDir(gameDir, slotOverrides?.Decomp);
        string? progressOverride = ResolveOverrideFile(gameDir, slotOverrides?.Progress);
        GameCanvasSnapshot snap = ScanSinglePcGame(title, gameDir, null, decompOverride, progressOverride, slotOverrides);
        snap.GameDir = gameDir;
        snap.DecompDir ??= decompOverride
            ?? (Directory.Exists(Path.Combine(gameDir, "decompiled")) ? Path.Combine(gameDir, "decompiled") : gameDir);
        return snap;
    }

    private GameCanvasSnapshot ScanSinglePcGame(
        string title,
        string gameDir,
        ManifestMeta? meta,
        string? decompOverride = null,
        string? progressOverride = null,
        ProjectSlotMap? slotOverrides = null)
    {
        string? resolvedDecomp = decompOverride;
        if (resolvedDecomp is null)
        {
            string decompiledSub = Path.Combine(gameDir, "decompiled");
            resolvedDecomp = Directory.Exists(decompiledSub) ? decompiledSub : Path.Combine(gameDir, "decomp");
        }
        string decompRoot = resolvedDecomp;
        string rosettaPath = Path.Combine(decompRoot, "rosetta_pe_telemetry.json");
        if (File.Exists(rosettaPath) && !File.Exists(Path.Combine(decompRoot, "ghidra_dump", "macro", "observer_telemetry.json")))
        {
            return BuildFarCryRosettaSnapshot(title, gameDir, rosettaPath, meta);
        }

        string defaultSummaryPath = Path.Combine(decompRoot, "docs", "progress", "summary.json");
        string? summaryPath = progressOverride is not null
            && progressOverride.EndsWith("summary.json", StringComparison.OrdinalIgnoreCase)
            && File.Exists(progressOverride)
            ? progressOverride
            : (File.Exists(defaultSummaryPath) ? defaultSummaryPath : null);
        if (summaryPath is not null)
        {
            return BuildPcSemanticSummarySnapshot(title, gameDir, decompRoot, summaryPath, meta, slotOverrides);
        }

        string tuReportPath = Path.Combine(decompRoot, "readability_and_tu_report.json");
        string telemetryPath = progressOverride is not null && progressOverride.EndsWith("observer_telemetry.json", StringComparison.OrdinalIgnoreCase)
            ? progressOverride
            : Path.Combine(decompRoot, "ghidra_dump", "macro", "observer_telemetry.json");
        string readinessPath = Path.Combine(decompRoot, "ghidra_dump", "macro", "mod_readiness.json");

        if (!File.Exists(telemetryPath))
        {
            PcIntakeManifest? intake = PcGameDeployService.TryReadIntakeManifest(gameDir);
            if (intake is not null)
            {
                return BuildPcIntakeSnapshot(title, gameDir, intake, slotOverrides);
            }
        }

        int totalBinFuncs = 0, engineFuncs = 0, verifiedFuncs = 0, middlewareFuncs = 0, crtFuncs = 0;
        long totalBytes = 0, engineBytes = 0, verifiedBytes = 0, quarantineBytes = 0;
        string binaryName = "Game.exe";
        var units = new List<UnitRow>();

        if (File.Exists(telemetryPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(telemetryPath));
                var r = doc.RootElement;
                binaryName = GetStr(r, "binary_name", binaryName);
                totalBinFuncs = GetInt(r, "total_binary_functions");
                engineFuncs = GetInt(r, "engine_functions");
                verifiedFuncs = GetInt(r, "verified_functions");
                middlewareFuncs = GetInt(r, "middleware_functions");
                crtFuncs = GetInt(r, "crt_functions");
                totalBytes = GetLong(r, "total_code_bytes");
                engineBytes = GetLong(r, "engine_code_bytes");
                verifiedBytes = GetLong(r, "verified_code_bytes");
                quarantineBytes = GetLong(r, "quarantine_code_bytes");

                if (r.TryGetProperty("subsystems", out var subs) && subs.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in subs.EnumerateObject())
                    {
                        var s = prop.Value;
                        int tot = GetInt(s, "tot");
                        int done = GetInt(s, "done");
                        long sBytes = GetLong(s, "bytes");
                        double p = tot > 0 ? Pct(done, tot) : 0;
                        units.Add(new UnitRow
                        {
                            Name = $"subsystem/{prop.Name}",
                            Category = "game",
                            SizeBytes = sBytes,
                            SizeLabel = FormatBytes(sBytes),
                            CodePct = p,
                            CodeLabel = $"{p:0.0}%",
                            FuncsLabel = $"{p:0.0}%",
                            NamedLabel = $"{p:0.0}%",
                            StatusLabel = done >= tot && tot > 0 ? "Named" : "Active",
                            IsComplete = done >= tot && tot > 0
                        });
                    }
                }
            }
            catch { }
        }

        int totalTuGroups = 0, multiTuGroups = 0;
        bool structsCompile = false;
        (int done, int total, double pct) structsCov = (0, 0, 0);
        (int done, int total, double pct) fieldsCov = (0, 0, 0);
        (int done, int total, double pct) fieldUsesCov = (0, 0, 0);
        int draftFiles = 0, draftClean = 0, draftFindings = 0, rawOffsetCasts = 0, gotos = 0, machineVars = 0;
        int l5Files = 0, l5Clean = 0, l5Findings = 0, l5Compiled = 0, abiMismatches = 0;

        if (File.Exists(tuReportPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(tuReportPath));
                var r = doc.RootElement;
                if (r.TryGetProperty("tu_scan", out var tu))
                {
                    totalTuGroups = GetInt(tu, "total_tu_groups");
                    multiTuGroups = GetInt(tu, "multi_function_tu_groups");
                    if (units.Count == 0 && tu.TryGetProperty("top_tu_groups", out var tops) && tops.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var g in tops.EnumerateArray().Take(25))
                        {
                            int cnt = GetInt(g, "function_count");
                            units.Add(new UnitRow
                            {
                                Name = $"{GetStr(g, "first_func")}..{GetStr(g, "last_func")}",
                                Category = "game",
                                SizeBytes = 0,
                                SizeLabel = $"{cnt} fns",
                                CodePct = 0,
                                CodeLabel = "draft",
                                FuncsLabel = $"{cnt} fns",
                                NamedLabel = $"{cnt}/{cnt}",
                                StatusLabel = "TU group",
                                IsComplete = false
                            });
                        }
                    }
                }

                if (r.TryGetProperty("readability_and_abi", out var ra))
                {
                    structsCompile = ra.TryGetProperty("reconstructed_structs_compiles", out var sc) && sc.ValueKind == JsonValueKind.True;
                    structsCov = ParseRatio(GetStr(ra, "structs_recovered"));
                    fieldsCov = ParseRatio(GetStr(ra, "struct_fields_named"));
                    abiMismatches = GetInt(ra, "cross_tu_abi_mismatch_count");

                    if (ra.TryGetProperty("draft_layer", out var dl))
                    {
                        draftFiles = GetInt(dl, "files_scanned");
                        draftClean = GetInt(dl, "clean_files");
                        draftFindings = GetInt(dl, "total_lint_findings");
                        fieldUsesCov = ParseRatio(GetStr(dl, "field_uses_named"));
                        rawOffsetCasts = GetInt(dl, "raw_pointer_offset_casts");
                        gotos = GetInt(dl, "gotos");
                        machineVars = GetInt(dl, "machine_vars");
                    }

                    if (ra.TryGetProperty("authored_l5_source", out var l5))
                    {
                        l5Files = GetInt(l5, "files");
                        l5Clean = GetInt(l5, "clean_files");
                        l5Findings = GetInt(l5, "lint_findings");
                        l5Compiled = GetInt(l5, "compile_passed");
                        abiMismatches += GetInt(l5, "abi_mismatch_count");
                    }
                }
            }
            catch { }
        }

        double hookablePct = 0;
        int caveCount = 0;
        if (File.Exists(readinessPath))
        {
            TryReadModReadinessMeta(readinessPath, out hookablePct, out caveCount);
        }

        double namedEnginePct = HonestPct(verifiedFuncs, Math.Max(engineFuncs, 1));
        int quarantineFuncs = middlewareFuncs + crtFuncs;
        double quarantinePct = HonestPct(quarantineFuncs, Math.Max(totalBinFuncs, 1));
        double mapPct = namedEnginePct;
        double discoveredTypesPct = HonestPct(structsCov.done + fieldsCov.done, structsCov.total + fieldsCov.total);
        double typesPct = mapPct >= 100.0 ? discoveredTypesPct : Math.Round(discoveredTypesPct * (mapPct / 100.0), 1);
        double cleanCPct = HonestPct(l5Clean > 0 ? l5Clean : l5Files, Math.Max(totalTuGroups, 1));
        if (l5Findings > 0)
        {
            cleanCPct = Math.Min(cleanCPct, 99.9);
        }
        double rawCompiledPct = HonestPct(l5Compiled, Math.Max(totalTuGroups, 1));
        double verifiedPct = abiMismatches == 0 ? rawCompiledPct : Math.Min(99.9, rawCompiledPct);
        double cappedHookablePct = hookablePct >= 100.0 ? 100.0 : Math.Min(hookablePct, 99.9);
        double modPct = verifiedPct > 0.0 ? Math.Round(cappedHookablePct * (verifiedPct / 100.0), 1) : 0.0;
        double l5CleanPct = l5Files > 0 ? HonestPct(l5Clean, l5Files) : 0.0;

        string engineLabel = meta?.Engine ?? "Custom Engine";
        string archLabel = meta?.Arch ?? "x86 Win32";
        string compLabel = meta?.Compiler ?? "MSVC";

        string badge = $"{verifiedPct:0.0}% DECOMP · {modPct:0.0}% MOD READY";
        string badgeHex = (verifiedPct >= 100.0 && modPct >= 100.0) ? "#10B981" : (mapPct > 0 ? "#38BDF8" : "#64748B");

        var readRows = new List<ReadabilityRow>
        {
            new() { Label = "Structs recovered", ValueLabel = $"{structsCov.pct:0.0}%", Detail = $"{structsCov.done:N0} of {structsCov.total:N0}", Percent = structsCov.pct },
            new() { Label = "Struct fields named", ValueLabel = $"{fieldsCov.pct:0.0}%", Detail = $"{fieldsCov.done:N0} of {fieldsCov.total:N0}", Percent = fieldsCov.pct },
            new() { Label = "Field uses named (draft)", ValueLabel = $"{fieldUsesCov.pct:0.0}%", Detail = $"{fieldUsesCov.done:N0} of {fieldUsesCov.total:N0}", Percent = fieldUsesCov.pct },
            new() { Label = "Authored L5 C99 TUs", ValueLabel = $"{l5CleanPct:0.0}%", Detail = l5Files > 0 ? $"{l5Clean} of {l5Files} TUs clean ({l5Compiled} compiled)" : "0 of 0 TUs", Percent = l5CleanPct }
        };

        var debtPills = new List<DebtPill>
        {
            new() { Label = "L5 lint", Count = l5Findings },
            new() { Label = "ABI mismatches", Count = abiMismatches },
            new() { Label = "Draft lint", Count = draftFindings },
            new() { Label = "Offset casts", Count = rawOffsetCasts },
            new() { Label = "Machine vars", Count = machineVars },
            new() { Label = "Gotos", Count = gotos }
        };

        return new GameCanvasSnapshot
        {
            PlatformId = Id,
            Title = title,
            Subtitle = $"{binaryName} · {engineLabel} · {compLabel}",
            TotalCodeBytes = engineBytes > 0
                ? engineBytes
                : (totalBytes > 0 ? totalBytes : (units.Sum(u => u.SizeBytes) > 0 ? units.Sum(u => u.SizeBytes) : totalBinFuncs * 128L)),
            StatusBadge = badge,
            StatusAccentHex = badgeHex,
            DataSourceNote = "PC Ghidra/TU Telemetry",
            DropdownPctLabel = $"{verifiedPct:0.0}% Decomp · {modPct:0.0}% Mod",
            DropdownPctHex = StageColor(verifiedPct),
            PrimaryPctLabel = $"{verifiedPct:0.0}% Decomp",
            PrimaryPctHex = StageColor(verifiedPct),
            SecondaryPctLabel = $"{modPct:0.0}% Mod",
            SecondaryPctHex = StageColor(modPct),
            PlatformStrip =
            [
                new() { Label = "BINARY", Value = $"{binaryName} ({archLabel})", AccentHex = "#6EE7B7" },
                new() { Label = "ENGINE", Value = engineLabel, AccentHex = "#CBD5E1" },
                new() { Label = "VERIFY", Value = "Semantic C99 (Clang)", AccentHex = "#6EE7B7" },
                new() { Label = "STRUCTS.H", Value = structsCompile ? "Clang OK" : "Not checked", AccentHex = structsCompile ? "#6EE7B7" : "#FCD34D" }
            ],
            PipelineSteps =
            [
                Step("0", "Blackbox & Lift", totalBinFuncs > 0 ? 100.0 : 0.0, $"{(totalBinFuncs > 0 ? 100 : 0)}%", $"{binaryName} · {totalBinFuncs:N0} fns",
                    detailKind: "intake",
                    summaryHeadline: $"{binaryName} ({archLabel}) · {engineLabel} ({compLabel})",
                    summaryNote: "Layer 0 untouched retail PE binary + Layer 1 headless Ghidra 12.2 mechanical function lift.",
                    metrics:
                    [
                        Metric("Retail Binary", binaryName, $"{archLabel} · {compLabel}", totalBinFuncs > 0 ? 100.0 : 0.0, "#6EE7B7"),
                        Metric("Total Binary Functions", $"{totalBinFuncs:N0}", $"{FormatBytes(totalBytes)} total code", 100.0, "#93C5FD"),
                        Metric("Engine vs Quarantine", $"{engineFuncs:N0} / {quarantineFuncs:N0}", $"{FormatBytes(engineBytes)} engine · {FormatBytes(quarantineBytes)} SDK", 100.0, "#CBD5E1"),
                        Metric("TU Groups Split", $"{totalTuGroups:N0}", $"{multiTuGroups:N0} multi-function TUs", totalTuGroups > 0 ? 100.0 : 0.0, "#6EE7B7")
                    ]),
                Step("1", "Symbols & SDK", mapPct, $"{mapPct:0.0}%", $"{verifiedFuncs:N0}/{engineFuncs:N0} · {quarantineFuncs:N0} SDK",
                    detailKind: "symbols",
                    summaryHeadline: $"{verifiedFuncs:N0} / {engineFuncs:N0} engine functions mapped · {quarantineFuncs:N0} SDK/CRT quarantined",
                    summaryNote: "Separates static CRT/middleware first, then assigns verified English names across engine subsystems.",
                    metrics:
                    [
                        Metric("Engine Fns Mapped", $"{mapPct:0.0}%", $"{verifiedFuncs:N0} of {engineFuncs:N0} engine functions", mapPct),
                        Metric("SDK/CRT Quarantined", $"{quarantineFuncs:N0}", $"{middlewareFuncs:N0} middleware · {crtFuncs:N0} CRT ({quarantinePct:0.0}%)", null, "#10B981"),
                        Metric("Remaining Unnamed", $"{Math.Max(0, engineFuncs - verifiedFuncs):N0}", "Unverified engine functions", null, Math.Max(0, engineFuncs - verifiedFuncs) == 0 ? "#10B981" : "#94A3B8")
                    ]),
                Step("2", "Types & Structs", typesPct, $"{typesPct:0.0}%", $"{structsCov.done}/{structsCov.total} structs · {fieldsCov.done:N0} flds",
                    detailKind: "types",
                    summaryHeadline: $"{structsCov.done}/{structsCov.total} structs · {fieldsCov.done:N0}/{fieldsCov.total:N0} fields · {(structsCompile ? "structs.h Clang OK" : "structs.h unchecked")}",
                    summaryNote: "Measures clean typing across structs & globals discovered so far — this denominator grows as new subsystems are mapped in Stage 1.",
                    metrics:
                    [
                        Metric("Structs Recovered", $"{structsCov.pct:0.0}%", $"{structsCov.done:N0} of {structsCov.total:N0} discovered structs", structsCov.pct),
                        Metric("Struct Fields Named", $"{fieldsCov.pct:0.0}%", $"{fieldsCov.done:N0} of {fieldsCov.total:N0} fields", fieldsCov.pct),
                        Metric("reconstructed_structs.h", structsCompile ? "Clang OK" : "Not checked", "i686-w64-windows-gnu -fsyntax-only", structsCompile ? 100.0 : 0.0, structsCompile ? "#10B981" : "#F59E0B")
                    ]),
                Step("3", "Clean C", cleanCPct, $"{cleanCPct:0.0}%", $"{l5Files}/{totalTuGroups} L5 · {draftClean}/{draftFiles} draft",
                    detailKind: "clean_c",
                    summaryHeadline: $"{l5Files:N0} L5 C99 TUs ({l5Clean:N0} clean) · {draftClean}/{draftFiles} draft TUs clean",
                    summaryNote: "Authored Layer-5 C99 translation units in source/engine/ vs Pass-2 draft TUs in macro/tu_sources/.",
                    metrics:
                    [
                        Metric("Authored L5 TUs", $"{l5Files:N0}", $"{l5Clean:N0} of {l5Files:N0} clean ({l5CleanPct:0.0}%)", l5CleanPct),
                        Metric("TU Group Coverage", $"{cleanCPct:0.0}%", $"of {totalTuGroups:N0} total TU groups", cleanCPct),
                        Metric("L5 / Draft Lint", $"{l5Findings:N0} / {draftFindings:N0}", "L5 findings / draft findings", null, l5Findings == 0 ? "#10B981" : "#F59E0B")
                    ]),
                Step("4", "Clang Verify", verifiedPct, $"{verifiedPct:0.0}%", $"{l5Compiled}/{totalTuGroups} ok · {abiMismatches} ABI",
                    detailKind: "verify",
                    summaryHeadline: $"{l5Compiled:N0} / {totalTuGroups:N0} L5 TUs compiled · {abiMismatches:N0} ABI mismatches",
                    summaryNote: "Strict host Clang compilation (-Wall -Wextra -Werror) and cross-TU ABI signature verification.",
                    metrics:
                    [
                        Metric("L5 TUs Compiled", $"{verifiedPct:0.0}%", $"{l5Compiled:N0} of {totalTuGroups:N0} TU groups", verifiedPct),
                        Metric("Cross-TU ABI Errors", $"{abiMismatches:N0}", "Signature & struct offset checks", null, abiMismatches == 0 ? "#10B981" : "#EF4444"),
                        Metric("L5 Lint Findings", $"{l5Findings:N0}", "15-rule strict readability gate", null, l5Findings == 0 ? "#10B981" : "#F59E0B")
                    ]),
                Step("5", "Mod Ready", modPct, $"{modPct:0.0}%", caveCount > 0 ? $"{caveCount:N0} caves · {modPct:0.0}%" : $"{modPct:0.0}% hookable",
                    detailKind: "port",
                    summaryHeadline: $"{modPct:0.0}% engine 5-byte hookable · {caveCount:N0} injection caves",
                    summaryNote: "Layer 4 deterministic machine contracts (entry_hook stolen lengths, IAT call sites, .text/.data caves) from mod_readiness.json.",
                    metrics:
                    [
                        Metric("5-Byte Hookable Engine", $"{modPct:0.0}%", "Safe entry detour coverage", modPct),
                        Metric("Injection Caves", $"{caveCount:N0}", "PE slack & .bss-safe caves", null, caveCount > 0 ? "#10B981" : "#94A3B8"),
                        Metric("TU Groups Indexed", $"{totalTuGroups:N0}", $"{multiTuGroups:N0} multi-function groups", null, "#38BDF8")
                    ])
            ],
            HeroCards =
            [
                new()
                {
                    Title = "Symbols & Quarantine",
                    Value = $"{mapPct:0.0}%",
                    Subtitle = $"{verifiedFuncs:N0} / {engineFuncs:N0} engine fns mapped",
                    SecondarySubtitle = $"{quarantineFuncs:N0} SDK/CRT quarantined",
                    Percent = mapPct,
                    AccentHex = StageColor(mapPct)
                },
                new()
                {
                    Title = "Semantic Decomp",
                    Value = $"{verifiedPct:0.0}%",
                    Subtitle = $"{l5Compiled:N0} / {totalTuGroups:N0} L5 TUs compiled",
                    SecondarySubtitle = $"{l5Files:N0} authored · {draftClean}/{draftFiles} draft clean",
                    Percent = verifiedPct,
                    AccentHex = StageColor(verifiedPct)
                },
                new()
                {
                    Title = "Mod Readiness",
                    Value = $"{modPct:0.0}%",
                    Subtitle = $"{modPct:0.0}% engine hookable",
                    SecondarySubtitle = caveCount > 0 ? $"{caveCount:N0} injection caves · {totalTuGroups:N0} TUs" : $"{totalTuGroups:N0} TU groups",
                    Percent = modPct,
                    AccentHex = StageColor(modPct)
                }
            ],
            Categories = [],
            ReadabilityRows = readRows,
            DebtPills = debtPills,
            Units = units,
            PortReport = BuildTelemetryPcPortReport(title, gameDir, slotOverrides)
        };
    }

    private static PortBoilerplateReport? BuildTelemetryPcPortReport(string title, string gameDir, ProjectSlotMap? slotOverrides)
    {
        string? portDir = ResolveOverrideDir(gameDir, slotOverrides?.Port);
        PcIntakeManifest? intake = PcGameDeployService.TryReadIntakeManifest(gameDir);
        if (string.IsNullOrWhiteSpace(portDir) && intake is null)
        {
            return null;
        }

        string? installDir = intake?.InstallDir;
        string? resolvedLaunchExe = PcGameDeployService.ResolveLaunchExecutable(intake);
        PcDeployStatus deployStatus = PcGameDeployService.GetDeployStatus(installDir, portDir);

        return new PortBoilerplateReport
        {
            GameTitle = title,
            PlatformLabel = "PC",
            PortName = deployStatus.IsDeployed
                ? $"Deployed ({deployStatus.DeployedFileCount} file(s))"
                : (deployStatus.StageFileCount > 0 ? $"Staged ({deployStatus.StageFileCount} file(s))" : "PC Mod / Port"),
            PortDir = portDir,
            SettingsJsonPath = !string.IsNullOrWhiteSpace(portDir) ? Path.Combine(portDir, "userdata", "settings.json") : null,
            MemcardDir = !string.IsNullOrWhiteSpace(portDir) ? Path.Combine(portDir, "userdata", "memcard") : null,
            ExePath = resolvedLaunchExe,
            LaunchArgs = intake?.LaunchArgs,
            WiredCount = (deployStatus.StageFileCount > 0 ? 1 : 0) + (deployStatus.IsDeployed ? 1 : 0),
            TotalCount = 2,
            Capabilities =
            [
                new()
                {
                    Category = "Deploy",
                    Name = "Clean Build & Game Folder Deploy",
                    IsWired = deployStatus.IsDeployed || deployStatus.StageFileCount > 0,
                    Detail = deployStatus.IsDeployed
                        ? $"Deployed {deployStatus.DeployedFileCount} file(s) to game folder"
                        : $"{deployStatus.StageFileCount} clean file(s) staged in out/ or deploy/",
                    NeedsWhat = "Build mod/port into out/ or deploy/"
                }
            ]
        };
    }

    private GameCanvasSnapshot BuildFarCryRosettaSnapshot(string title, string gameDir, string rosettaPath, ManifestMeta? meta)
    {
        int dllCount = 0, totalFuncs = 0, alignedFuncs = 0, caves = 0;
        double alignedPct = 0;
        var units = new List<UnitRow>();

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(rosettaPath));
            var r = doc.RootElement;
            dllCount = GetInt(r, "core_dll_count");
            totalFuncs = GetInt(r, "total_binary_functions");
            alignedFuncs = GetInt(r, "total_aligned_functions");
            caves = GetInt(r, "total_code_caves_16b");
            if (r.TryGetProperty("overall_aligned_pct", out var ap) && ap.TryGetDouble(out double d))
            {
                alignedPct = d;
            }
            if (r.TryGetProperty("core_modules", out var mods) && mods.ValueKind == JsonValueKind.Array)
            {
                foreach (var mod in mods.EnumerateArray())
                {
                    string modName = GetStr(mod, "module");
                    long sizeB = GetLong(mod, "size_bytes");
                    int modTotalFns = GetInt(mod, "total_functions");
                    int modAligned = GetInt(mod, "aligned_functions");
                    double mp = modTotalFns > 0 ? Pct(modAligned, modTotalFns) : 0;
                    units.Add(new UnitRow
                    {
                        Name = GetStr(mod, "binary", modName),
                        Category = "game",
                        SizeBytes = sizeB,
                        SizeLabel = FormatBytes(sizeB),
                        CodePct = mp,
                        CodeLabel = $"{mp:0.0}%",
                        FuncsLabel = modTotalFns > 0 ? $"{mp:0.0}%" : "0.0%",
                        NamedLabel = $"{(GetInt(mod, "iat_imports_count") > 0 ? 100.0 : 0.0):0.0}%",
                        StatusLabel = "Rosetta",
                        IsComplete = false
                    });
                }
            }
        }
        catch { }

        string refSrcDir = Path.Combine(gameDir, "reference_src");
        int refCount = Directory.Exists(refSrcDir)
            ? Directory.EnumerateFiles(refSrcDir, "*.*", SearchOption.AllDirectories)
                .Count(f => f.EndsWith(".c", StringComparison.OrdinalIgnoreCase)
                         || f.EndsWith(".cpp", StringComparison.OrdinalIgnoreCase)
                         || f.EndsWith(".h", StringComparison.OrdinalIgnoreCase))
            : 0;
        double mapPct = Math.Min(alignedPct, 99.9);
        double verifiedPct = 0.0;
        double modPct = caves > 0 ? Math.Min(alignedPct, 99.9) : 0.0;

        return new GameCanvasSnapshot
        {
            PlatformId = Id,
            Title = title,
            Subtitle = $"{dllCount} Win32 DLLs · CryEngine 1.34 Rosetta Reference",
            TotalCodeBytes = units.Sum(u => u.SizeBytes),
            StatusBadge = $"REF SILO · {mapPct:0.0}% ANCHORED",
            StatusAccentHex = "#38BDF8",
            DataSourceNote = "rosetta_pe_telemetry.json",
            DropdownPctLabel = $"{verifiedPct:0.0}% Decomp · {modPct:0.0}% Mod",
            DropdownPctHex = StageColor(verifiedPct),
            PrimaryPctLabel = $"{verifiedPct:0.0}% Decomp",
            PrimaryPctHex = StageColor(verifiedPct),
            SecondaryPctLabel = $"{modPct:0.0}% Mod",
            SecondaryPctHex = StageColor(modPct),
            PlatformStrip =
            [
                new() { Label = "MODULES", Value = $"{dllCount} core DLLs", AccentHex = "#6EE7B7" },
                new() { Label = "ENGINE", Value = meta?.Engine ?? "CryEngine 1.34", AccentHex = "#CBD5E1" },
                new() { Label = "REF SRC", Value = $"{refCount:N0} CryEngine C++/H", AccentHex = "#93C5FD" },
                new() { Label = "MODE", Value = "Rosetta Reference", AccentHex = "#CBD5E1" }
            ],
            PipelineSteps =
            [
                Step("0", "Blackbox & Ref", 100.0, "100%", $"{dllCount} DLLs · {refCount:N0} src",
                    detailKind: "intake",
                    summaryHeadline: $"{dllCount} Win32 DLLs · {refCount:N0} CryEngine 1.34 reference source files",
                    summaryNote: "Rosetta reference silo pairing retail Bin32 DLLs against untouched CryEngine 1.34 source.",
                    metrics:
                    [
                        Metric("Core Win32 DLLs", $"{dllCount:N0}", $"{units.Count:N0} modules audited", 100.0, "#6EE7B7"),
                        Metric("Total DLL Functions", $"{totalFuncs:N0}", $"{alignedFuncs:N0} anchored to ref src", 100.0, "#93C5FD"),
                        Metric("Reference C++/H Files", $"{refCount:N0}", meta?.Engine ?? "CryEngine 1.34", 100.0, "#CBD5E1")
                    ]),
                Step("1", "Symbols & Ref", mapPct, $"{mapPct:0.0}%", $"{alignedFuncs:N0}/{totalFuncs:N0} anchored",
                    detailKind: "symbols",
                    summaryHeadline: $"{alignedFuncs:N0} / {totalFuncs:N0} functions anchored ({mapPct:0.0}%)",
                    summaryNote: "Functions anchored between retail Win32 DLLs and CryEngine 1.34 reference C++.",
                    metrics:
                    [
                        Metric("Functions Anchored", $"{mapPct:0.0}%", $"{alignedFuncs:N0} of {totalFuncs:N0} functions", mapPct),
                        Metric("Ref C++/H Indexed", $"{refCount:N0}", "CryEngine 1.34 Rosetta tree", null, "#38BDF8")
                    ]),
                Step("2", "Types & Structs", 100.0, "100%", "CryEngine 1.34 headers",
                    detailKind: "types",
                    summaryHeadline: $"100% CryEngine 1.34 headers present ({refCount:N0} C++/H files)",
                    summaryNote: "Measures clean typing across structs & globals discovered so far — this denominator grows as new subsystems are mapped in Stage 1.",
                    metrics:
                    [
                        Metric("Reference Headers", "100.0%", $"{refCount:N0} C++/H files in reference_src/", 100.0)
                    ]),
                Step("3", "Clean C++", 0.0, "0.0%", "Ref-only silo",
                    detailKind: "clean_c",
                    summaryHeadline: "Reference-only Rosetta silo (no rebuild target)",
                    summaryNote: "Far Cry serves as the Layer-5 CryEngine Rosetta Stone for downstream analysis.",
                    metrics:
                    [
                        Metric("DLLs Rebuilt", "0", $"of {dllCount:N0} core DLLs", 0.0)
                    ]),
                Step("4", "Build Verify", 0.0, "0.0%", $"0/{dllCount} DLLs rebuilt",
                    detailKind: "verify",
                    summaryHeadline: $"0 / {dllCount} DLLs rebuilt (Rosetta reference silo)",
                    summaryNote: "Reference silo only; core DLLs are audited for mod anchors and injection caves.",
                    metrics:
                    [
                        Metric("Core DLLs Audited", $"{units.Count:N0}/{dllCount:N0}", "rosetta_pe_telemetry.json", HonestPct(units.Count, Math.Max(dllCount, 1)))
                    ]),
                Step("5", "Mod Ready", modPct, $"{modPct:0.0}%", $"{caves:N0} caves",
                    detailKind: "port",
                    summaryHeadline: $"{modPct:0.0}% anchored · {caves:N0} 16B injection caves",
                    summaryNote: "Mod readiness across audited Far Cry Win32 DLLs.",
                    metrics:
                    [
                        Metric("Mod Anchor Coverage", $"{modPct:0.0}%", $"{alignedFuncs:N0} / {totalFuncs:N0} functions", modPct),
                        Metric("16B Injection Caves", $"{caves:N0}", $"{units.Count:N0} / {dllCount:N0} DLLs audited", null, "#10B981")
                    ])
            ],
            HeroCards =
            [
                new()
                {
                    Title = "Symbols & Anchors",
                    Value = $"{mapPct:0.0}%",
                    Subtitle = $"{alignedFuncs:N0} / {totalFuncs:N0} functions anchored",
                    SecondarySubtitle = $"{refCount:N0} CryEngine C++/H files indexed",
                    Percent = mapPct,
                    AccentHex = StageColor(mapPct)
                },
                new()
                {
                    Title = "Decomp Progress",
                    Value = $"{verifiedPct:0.0}%",
                    Subtitle = "Reference-only Rosetta silo",
                    SecondarySubtitle = $"0 / {dllCount} DLLs rebuilt",
                    Percent = verifiedPct,
                    AccentHex = StageColor(verifiedPct)
                },
                new()
                {
                    Title = "Mod Readiness",
                    Value = $"{modPct:0.0}%",
                    Subtitle = $"{caves:N0} 16B injection caves",
                    SecondarySubtitle = $"{units.Count} / {dllCount} core DLLs audited",
                    Percent = modPct,
                    AccentHex = StageColor(modPct)
                }
            ],
            Categories = [],
            ReadabilityRows =
            [
                new() { Label = "Core DLLs audited", ValueLabel = $"{HonestPct(units.Count, Math.Max(dllCount, 1)):0.0}%", Detail = $"{units.Count} of {dllCount}", Percent = HonestPct(units.Count, Math.Max(dllCount, 1)) }
            ],
            DebtPills = [new() { Label = "Ref-only silo", Count = 0 }],
            Units = units
        };
    }

    private static void TryReadModReadinessMeta(string path, out double hookablePct, out int caveCount)
    {
        hookablePct = 0;
        caveCount = 0;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            byte[] buf = new byte[Math.Min(4096, (int)fs.Length)];
            int read = fs.Read(buf, 0, buf.Length);
            string head = System.Text.Encoding.UTF8.GetString(buf, 0, read);
            var hm = Regex.Match(head, @"""hookable_engine_pct""\s*:\s*([0-9.]+)");
            if (hm.Success && double.TryParse(hm.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double p))
            {
                hookablePct = p;
            }
            foreach (string key in new[] { "code_caves_ready_count", "code_caves_raw_slack_count", "bss_caves_runtime_count" })
            {
                var cm = Regex.Match(head, $@"""{key}""\s*:\s*(\d+)");
                if (cm.Success && int.TryParse(cm.Groups[1].Value, out int n))
                {
                    caveCount += n;
                }
            }
        }
        catch { }
    }

    private static Dictionary<string, ManifestMeta> LoadManifestMeta(string manifestPath)
    {
        var map = new Dictionary<string, ManifestMeta>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(manifestPath)) return map;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
            if (doc.RootElement.TryGetProperty("projects", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in arr.EnumerateArray())
                {
                    string t = GetStr(p, "title");
                    if (!string.IsNullOrEmpty(t))
                    {
                        map[t.ToLowerInvariant()] = new ManifestMeta(
                            GetStr(p, "engine", "Custom Engine"),
                            GetStr(p, "architecture", "x86 Win32"),
                            GetStr(p, "compiler", "MSVC"));
                    }
                }
            }
        }
        catch { }
        return map;
    }

    private GameCanvasSnapshot BuildPcIntakeSnapshot(
        string title,
        string semanticDir,
        PcIntakeManifest intake,
        ProjectSlotMap? slotOverrides)
    {
        string? portDir = ResolveOverrideDir(semanticDir, slotOverrides?.Port);
        string installDir = intake.InstallDir;
        string mainExeRel = intake.MainExeRelative;
        string mainExeName = Path.GetFileName(mainExeRel);
        string? resolvedLaunchExe = PcGameDeployService.ResolveLaunchExecutable(intake);

        PcIntakeBinaryRecord? mainBin = intake.Binaries.FirstOrDefault(b =>
            string.Equals(b.RelativePath, mainExeRel, StringComparison.OrdinalIgnoreCase)) ?? intake.Binaries.FirstOrDefault();
        string arch = mainBin?.Architecture ?? "x86";
        long totalSnapBytes = intake.Binaries.Sum(b => b.SizeBytes);

        string decompDir = Path.Combine(semanticDir, "decomp");
        int decompSrcFiles = Directory.Exists(Path.Combine(decompDir, "src"))
            ? Directory.EnumerateFiles(Path.Combine(decompDir, "src"), "*.*", SearchOption.AllDirectories)
                .Count(f => f.EndsWith(".c", StringComparison.OrdinalIgnoreCase)
                         || f.EndsWith(".cpp", StringComparison.OrdinalIgnoreCase)
                         || f.EndsWith(".h", StringComparison.OrdinalIgnoreCase))
            : 0;
        bool hasGhidraArtifacts = Directory.Exists(Path.Combine(decompDir, "ghidra_dump"))
            || File.Exists(Path.Combine(decompDir, "config", "symbols.json"))
            || decompSrcFiles > 0;
        double symbolsPct = decompSrcFiles > 0 ? 50.0 : (hasGhidraArtifacts ? 25.0 : 0.0);

        int modSrcFiles = !string.IsNullOrWhiteSpace(portDir) && Directory.Exists(Path.Combine(portDir, "src"))
            ? Directory.EnumerateFiles(Path.Combine(portDir, "src"), "*.*", SearchOption.AllDirectories)
                .Count(f => f.EndsWith(".c", StringComparison.OrdinalIgnoreCase)
                         || f.EndsWith(".cpp", StringComparison.OrdinalIgnoreCase)
                         || f.EndsWith(".h", StringComparison.OrdinalIgnoreCase))
            : 0;
        int cSrcCount = decompSrcFiles + modSrcFiles;
        double cCodePct = cSrcCount > 0 ? 50.0 : 0.0;

        PcDeployStatus deployStatus = PcGameDeployService.GetDeployStatus(installDir, portDir);
        double buildDeployPct = deployStatus.IsDeployed
            ? 100.0
            : (deployStatus.StageFileCount > 0 ? 60.0 : 0.0);

        string buildDetail = deployStatus.IsDeployed
            ? $"Deployed ({deployStatus.DeployedFileCount} files)"
            : (deployStatus.StageFileCount > 0
                ? $"{deployStatus.StageFileCount} file(s) ready to deploy"
                : "Not built yet");

        var units = intake.Binaries.Select(b => new UnitRow
        {
            Name = b.RelativePath,
            Category = b.RelativePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? "exe" : "dll",
            SizeBytes = b.SizeBytes,
            SizeLabel = FormatBytes(b.SizeBytes),
            CodePct = 100.0,
            CodeLabel = b.Architecture,
            FuncsLabel = b.Sha256.Length >= 8 ? b.Sha256[..8] : "-",
            NamedLabel = b.RelativePath.Equals(mainExeRel, StringComparison.OrdinalIgnoreCase) ? "Main EXE" : "DLL",
            StatusLabel = "Snapshotted",
            IsComplete = true
        }).ToList();

        var portReport = new PortBoilerplateReport
        {
            GameTitle = title,
            PlatformLabel = "PC",
            PortName = deployStatus.IsDeployed
                ? $"Deployed ({deployStatus.DeployedFileCount} file(s))"
                : (deployStatus.StageFileCount > 0 ? $"Staged ({deployStatus.StageFileCount} file(s))" : "PC Mod / Port"),
            PortDir = portDir,
            SettingsJsonPath = !string.IsNullOrWhiteSpace(portDir) ? Path.Combine(portDir, "userdata", "settings.json") : null,
            MemcardDir = !string.IsNullOrWhiteSpace(portDir) ? Path.Combine(portDir, "userdata", "memcard") : null,
            ExePath = resolvedLaunchExe,
            LaunchArgs = intake.LaunchArgs,
            WiredCount = (deployStatus.StageFileCount > 0 ? 1 : 0) + (deployStatus.IsDeployed ? 1 : 0),
            TotalCount = 2,
            Capabilities =
            [
                new()
                {
                    Category = "Intake",
                    Name = "Frozen PE Binaries (semantic/intake/)",
                    IsWired = intake.Binaries.Count > 0,
                    Detail = $"{intake.Binaries.Count} binary file(s) snapshotted ({FormatBytes(totalSnapBytes)})",
                    NeedsWhat = "Link a PC game folder from Workspace"
                },
                new()
                {
                    Category = "Deploy",
                    Name = "Clean Build & Game Folder Deploy",
                    IsWired = deployStatus.IsDeployed || deployStatus.StageFileCount > 0,
                    Detail = deployStatus.IsDeployed
                        ? $"Deployed {deployStatus.DeployedFileCount} file(s) to game folder ({deployStatus.BackedUpFileCount} vanilla backup(s))"
                        : (deployStatus.StageFileCount > 0
                            ? $"{deployStatus.StageFileCount} clean file(s) staged — click Deploy to Game"
                            : "Build DLL/EXE into pc port/<Game>/out/ (or deploy/)"),
                    NeedsWhat = "Build mod/port into out/ or deploy/"
                }
            ]
        };

        long estCodeBytes = intake.EstimatedCodeBytes ?? 0;
        string? estCodeSource = intake.EstimatedCodeSource;
        if (estCodeBytes <= 0)
        {
            string intakeDir = Path.Combine(semanticDir, "intake");
            CodeSizeEstimate? est = BinaryCodeEstimatorService.EstimatePcBinaries(
                intakeDir,
                intake.Binaries.Select(b => b.RelativePath).ToList());
            if (est is not null && est.EstimatedCodeBytes > 0)
            {
                estCodeBytes = est.EstimatedCodeBytes;
                estCodeSource = est.SourceLabel;
            }
        }

        return new GameCanvasSnapshot
        {
            PlatformId = Id,
            Title = title,
            Subtitle = $"Windows {arch} · {mainExeName} · {intake.Binaries.Count} snapshotted binaries",
            TotalCodeBytes = estCodeBytes > 0 ? estCodeBytes : totalSnapBytes,
            IsCodeSizeEstimated = estCodeBytes > 0,
            CodeSizeEstimateNote = estCodeBytes > 0 ? (estCodeSource ?? "PE .text (est. non-SDK)") : null,
            StatusBadge = deployStatus.IsDeployed ? "DEPLOYED" : "LINKED PC GAME",
            StatusAccentHex = deployStatus.IsDeployed ? "#10B981" : "#22C55E",
            DataSourceNote = $"Intake snapshot: {Path.Combine(semanticDir, "intake", PcGameDeployService.IntakeManifestFileName)}",
            PcInstallDir = installDir,
            PrimaryPctLabel = $"{cCodePct:0.0}%",
            PrimaryPctHex = StageColor(cCodePct),
            SecondaryPctLabel = deployStatus.IsDeployed ? "DEPLOYED" : (deployStatus.StageFileCount > 0 ? "READY" : "INTAKE"),
            SecondaryPctHex = deployStatus.IsDeployed ? "#10B981" : "#22C55E",
            DropdownPctLabel = $"{intake.Binaries.Count} PE",
            DropdownPctHex = "#22C55E",
            PortReport = portReport,
            PlatformStrip =
            [
                new() { Label = "MAIN BINARY", Value = $"{mainExeName} ({arch})", AccentHex = "#22C55E" },
                new() { Label = "SNAPSHOT", Value = $"{intake.Binaries.Count} file(s) · {FormatBytes(totalSnapBytes)}", AccentHex = "#38BDF8" },
                new() { Label = "DEPLOY", Value = deployStatus.IsDeployed ? "DEPLOYED" : (deployStatus.StageFileCount > 0 ? $"{deployStatus.StageFileCount} STAGED" : "VANILLA"), AccentHex = deployStatus.IsDeployed ? "#10B981" : "#94A3B8" }
            ],
            PipelineSteps =
            [
                Step("1", "Binary Intake", 100.0, "100.0%", $"{intake.Binaries.Count} PE file(s)",
                    detailKind: "intake",
                    summaryHeadline: $"{intake.Binaries.Count} PE binaries snapshotted ({FormatBytes(totalSnapBytes)})",
                    summaryNote: $"Frozen read-only copy in semantic/<Game>/intake/ from '{installDir}'. Original game folder untouched.",
                    metrics:
                    [
                        Metric("Main Executable", mainExeRel, $"PE {arch}", 100.0, "#22C55E"),
                        Metric("Total Snapshotted", $"{intake.Binaries.Count}", FormatBytes(totalSnapBytes), 100.0, "#38BDF8"),
                        Metric("Install Folder", Directory.Exists(installDir) ? "Connected" : "Missing", installDir, Directory.Exists(installDir) ? 100.0 : 0.0, Directory.Exists(installDir) ? "#10B981" : "#EF4444")
                    ]),
                Step("2", "Symbols & RE", symbolsPct, $"{symbolsPct:0.0}%", decompSrcFiles > 0 ? $"{decompSrcFiles} C files" : (hasGhidraArtifacts ? "RE started" : "Pending"),
                    detailKind: "symbols",
                    summaryHeadline: hasGhidraArtifacts ? $"Decomp / RE files detected ({decompSrcFiles} C/H)" : "Ready for Ghidra / headless analysis",
                    summaryNote: "Analyze binaries inside semantic/<Game>/intake/ with Ghidra and store symbols/types inside semantic/<Game>/decomp/.",
                    metrics:
                    [
                        Metric("Decomp Sources", $"{decompSrcFiles}", "Files in semantic/decomp/src/", symbolsPct),
                        Metric("Intake Snapshot", mainExeName, "Target for Ghidra analysis", 100.0, "#22C55E")
                    ]),
                Step("3", "Clean Code", cCodePct, $"{cCodePct:0.0}%", cSrcCount > 0 ? $"{cSrcCount} source file(s)" : "Ready to author",
                    detailKind: "decomp",
                    summaryHeadline: $"{cSrcCount} clean C/C++/H file(s) in Golem staging",
                    summaryNote: "Clean code stays strictly inside Golem (semantic/ & pc port/) — zero mixing with the retail game folder.",
                    metrics:
                    [
                        Metric("pc port/ Sources", $"{modSrcFiles}", "Clean mod/hook/port code", modSrcFiles > 0 ? 100.0 : 0.0, "#22C55E"),
                        Metric("semantic/ Sources", $"{decompSrcFiles}", "Clean C/C++ decomp units", decompSrcFiles > 0 ? 100.0 : 0.0, "#38BDF8")
                    ]),
                Step("4", "Build & Deploy", buildDeployPct, buildDeployPct >= 100.0 ? "DEPLOYED" : $"{buildDeployPct:0.0}%", buildDetail,
                    detailKind: "port",
                    summaryHeadline: deployStatus.IsDeployed
                        ? $"Deployed {deployStatus.DeployedFileCount} file(s) to game folder"
                        : buildDetail,
                    summaryNote: "Golem deploys built files from pc port/<Game>/out/ (or deploy/) deterministically and supports 1-click Restore Vanilla.",
                    metrics:
                    [
                        Metric("Staged Output", $"{deployStatus.StageFileCount} file(s)", FormatBytes(deployStatus.StageTotalBytes), deployStatus.StageFileCount > 0 ? 100.0 : 0.0, "#38BDF8"),
                        Metric("Game Folder", deployStatus.IsDeployed ? "DEPLOYED" : "VANILLA", $"{deployStatus.BackedUpFileCount} vanilla backup(s)", deployStatus.IsDeployed ? 100.0 : 0.0, deployStatus.IsDeployed ? "#10B981" : "#94A3B8")
                    ])
            ],
            HeroCards =
            [
                new()
                {
                    Title = "Binary Intake",
                    Value = $"{intake.Binaries.Count} PE",
                    Subtitle = $"{mainExeName} ({arch})",
                    SecondarySubtitle = $"{FormatBytes(totalSnapBytes)} frozen in intake/",
                    Percent = 100.0,
                    AccentHex = "#22C55E"
                },
                new()
                {
                    Title = "Clean Code Staging",
                    Value = $"{cSrcCount}",
                    Subtitle = $"{modSrcFiles} in pc port/ · {decompSrcFiles} in decomp/",
                    SecondarySubtitle = "Isolated from retail folder",
                    Percent = cCodePct,
                    AccentHex = StageColor(cCodePct)
                },
                new()
                {
                    Title = "Game Folder Deploy",
                    Value = deployStatus.IsDeployed ? "DEPLOYED" : "VANILLA",
                    Subtitle = buildDetail,
                    SecondarySubtitle = deployStatus.BackedUpFileCount > 0 ? $"{deployStatus.BackedUpFileCount} vanilla backup(s)" : "1-click Deploy / Restore",
                    Percent = buildDeployPct,
                    AccentHex = deployStatus.IsDeployed ? "#10B981" : StageColor(buildDeployPct)
                }
            ],
            Categories = [],
            ReadabilityRows =
            [
                new() { Label = "Frozen PE snapshot", ValueLabel = "100.0%", Detail = $"{intake.Binaries.Count} binary file(s) in semantic/intake/", Percent = 100.0 },
                new() { Label = "Staged build output", ValueLabel = deployStatus.StageFileCount > 0 ? "Ready" : "Empty", Detail = $"{deployStatus.StageFileCount} clean file(s) in out/ or deploy/", Percent = deployStatus.StageFileCount > 0 ? 100.0 : 0.0 }
            ],
            DebtPills =
            [
                new() { Label = deployStatus.IsDeployed ? "Deployed to game" : "Clean Golem staging", Count = 0 }
            ],
            Units = units
        };
    }

    private GameCanvasSnapshot BuildPcSemanticSummarySnapshot(
        string title,
        string gameDir,
        string decompRoot,
        string summaryPath,
        ManifestMeta? meta,
        ProjectSlotMap? slotOverrides)
    {
        string binaryName = "Game.exe";
        string generated = "live";
        long matchedCode = 0, completeCode = 0, totalCode = 0;
        long matchedFuncs = 0, namedFuncs = 0, totalFuncs = 0, gameTotalFuncs = 0;
        long sdkFuncs = 0, sdkCodeBytes = 0;
        long oracleOverrides = 0, shadowCalls = 0, shadowMismatches = 0;
        long completeUnits = 0, totalUnits = 0;
        int authoredFiles = 0, authoredFuncs = 0, cleanFiles = 0, lintFindings = 0, unresolvedUnique = 0;
        long authoredBytes = 0;
        long recStructs = 0, totStructs = 0, namedFields = 0, totFields = 0, namedGlobals = 0, totGlobals = 0;
        long fieldUses = 0, namedFieldUses = 0;
        int fnPtrCasts = 0, gotos = 0, plainCasts = 0, rawCases = 0, placeholderParams = 0;
        int i686Pass = 0, cconvMismatches = 0, crossTuAbiMismatches = 0;
        var units = new List<UnitRow>();
        PipelineStep? stage5Step = null;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(summaryPath));
            var root = doc.RootElement;
            binaryName = GetStr(root, "elf", binaryName);
            generated = GetStr(root, "generated", generated);
            stage5Step = BuildStage5DecompReadyStep(root, gameDir, title);
            gameTotalFuncs = ResolveStudioTotalFuncs(root, 0);

            if (root.TryGetProperty("categories", out var catArr) && catArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in catArr.EnumerateArray())
                {
                    if (c.ValueKind == JsonValueKind.Object
                        && string.Equals(GetStr(c, "id"), "sce", StringComparison.OrdinalIgnoreCase)
                        && c.TryGetProperty("measures", out var cm))
                    {
                        sdkFuncs = GetLong(cm, "total_functions");
                        sdkCodeBytes = GetLong(cm, "total_code");
                    }
                }
            }

            if (root.TryGetProperty("measures", out var m))
            {
                matchedCode = GetLong(m, "semantic_verified_code", GetLong(m, "matched_code"));
                completeCode = GetLong(m, "complete_code");
                totalCode = GetLong(m, "total_code");
                matchedFuncs = GetLong(m, "semantic_verified_functions", GetLong(m, "matched_functions"));
                namedFuncs = GetLong(m, "named_functions");
                totalFuncs = GetLong(m, "total_functions");
                oracleOverrides = GetLong(m, "oracle_verified_functions");
                shadowCalls = GetLong(m, "oracle_shadow_calls");
                shadowMismatches = GetLong(m, "oracle_shadow_mismatches");
                completeUnits = GetLong(m, "complete_units");
                totalUnits = GetLong(m, "total_units");
            }

            if (root.TryGetProperty("authored_c", out var ac))
            {
                authoredFiles = GetInt(ac, "files");
                authoredFuncs = GetInt(ac, "functions");
                authoredBytes = GetLong(ac, "code_bytes");
                cleanFiles = GetInt(ac, "clean_files");
                lintFindings = GetInt(ac, "lint_findings");
                unresolvedUnique = GetInt(ac, "unresolved_extern_unique");
            }

            if (root.TryGetProperty("readability", out var r))
            {
                recStructs = GetLong(r, "recovered_structs");
                totStructs = GetLong(r, "total_structs");
                namedFields = GetLong(r, "named_fields");
                totFields = GetLong(r, "total_fields");
                namedGlobals = GetLong(r, "named_globals");
                totGlobals = GetLong(r, "total_globals");
                fieldUses = GetLong(r, "field_uses");
                namedFieldUses = GetLong(r, "named_field_uses");
                fnPtrCasts = GetInt(r, "fn_ptr_casts");
                gotos = GetInt(r, "gotos");
                plainCasts = GetInt(r, "plain_pointer_casts");
                rawCases = GetInt(r, "raw_case_labels");
                placeholderParams = GetInt(r, "placeholder_params");
            }

            if (root.TryGetProperty("units", out var uArr) && uArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var u in uArr.EnumerateArray())
                {
                    long ct = GetLong(u, "code_total");
                    long cm = GetLong(u, "code_matched");
                    long ft = GetLong(u, "functions_total");
                    long fm = GetLong(u, "functions_matched");
                    long fn = GetLong(u, "functions_named");
                    bool comp = u.TryGetProperty("complete", out var cmp) && cmp.ValueKind == JsonValueKind.True;
                    double rowPct = ct > 0 ? Pct(cm, ct) : (comp ? 100.0 : 0.0);
                    double fnPct = ft > 0 ? Pct(fm, ft) : (comp ? 100.0 : 0.0);
                    double nmPct = ft > 0 ? Pct(fn, ft) : (comp ? 100.0 : 0.0);
                    units.Add(new UnitRow
                    {
                        Name = GetStr(u, "name"),
                        Category = GetStr(u, "category", "game"),
                        SizeBytes = ct,
                        SizeLabel = ct > 0 ? FormatBytes(ct) : "—",
                        CodePct = rowPct,
                        CodeLabel = $"{rowPct:0.0}%",
                        FuncsLabel = $"{fnPct:0.0}%",
                        NamedLabel = $"{nmPct:0.0}%",
                        StatusLabel = GetStr(u, "status", comp ? "Semantic C99" : "ASM"),
                        IsComplete = comp
                    });
                }
            }
        }
        catch { }

        double hookablePct = 0.0;
        int caveCount = 0;
        string readinessPath = Path.Combine(decompRoot, "ghidra_dump", "macro", "mod_readiness.json");
        if (File.Exists(readinessPath))
        {
            TryReadModReadinessMeta(readinessPath, out hookablePct, out caveCount);
        }

        string verifyReportPath = Path.Combine(decompRoot, "build", "semantic_verify_report.json");
        bool hasAbiReport = File.Exists(verifyReportPath);
        if (hasAbiReport)
        {
            try
            {
                using var vdoc = JsonDocument.Parse(File.ReadAllText(verifyReportPath));
                var vr = vdoc.RootElement;
                i686Pass = GetInt(vr, "clang_i686_pass");
                cconvMismatches = GetInt(vr, "cconv_mismatches");
                crossTuAbiMismatches = GetInt(vr, "cross_tu_abi_mismatches");
            }
            catch { }
        }

        stage5Step ??= BuildStage5DecompReadyStep(null, gameDir, title);
        long studioTotalFuncs = gameTotalFuncs > 0 ? gameTotalFuncs : totalFuncs;
        long quarantineFuncs = sdkFuncs > 0 ? sdkFuncs : Math.Max(0, totalFuncs - studioTotalFuncs);
        double namedPct = HonestPct(namedFuncs, Math.Max(totalFuncs, 1));
        double quarantinePct = HonestPct(quarantineFuncs, Math.Max(totalFuncs, 1));
        double discoveredTypesPct = HonestPct(recStructs + namedFields + namedGlobals, Math.Max(totStructs + totFields + totGlobals, 1));
        double typesPct = namedPct >= 100.0 ? discoveredTypesPct : Math.Round(discoveredTypesPct * (namedPct / 100.0), 1);

        long cleanCBytes = Math.Max(completeCode, authoredBytes);
        long cleanCFuncs = Math.Max(authoredFuncs, matchedFuncs);
        double rawByteC99 = totalCode > 0 ? HonestPct(cleanCBytes, totalCode, decimals: 2) : 0.0;
        double rawFuncC99 = studioTotalFuncs > 0 ? HonestPct(cleanCFuncs, studioTotalFuncs, decimals: 2) : rawByteC99;
        double c99Pct = (studioTotalFuncs > 0 && cleanCFuncs < studioTotalFuncs && cleanCBytes >= totalCode)
            ? rawFuncC99
            : rawByteC99;
        if (authoredFiles > 0 && cleanFiles < authoredFiles)
        {
            c99Pct = Math.Round(c99Pct * ((double)cleanFiles / authoredFiles), 2);
        }
        if (lintFindings > 0 || (studioTotalFuncs > 0 && cleanCFuncs < studioTotalFuncs))
        {
            c99Pct = Math.Min(c99Pct, 99.99);
        }

        int abiMismatches = crossTuAbiMismatches + cconvMismatches + unresolvedUnique;
        double rawVerifiedPct = (studioTotalFuncs > 0 && matchedFuncs < studioTotalFuncs && matchedCode >= totalCode)
            ? HonestPct(matchedFuncs, studioTotalFuncs, decimals: 2)
            : HonestPct(matchedCode, Math.Max(totalCode, 1), decimals: 2);
        double verifiedPct = abiMismatches == 0 && (authoredFiles == 0 || cleanFiles >= authoredFiles)
            ? rawVerifiedPct
            : Math.Min(99.9, rawVerifiedPct);

        string engineLabel = meta?.Engine ?? "Custom Engine";
        string archLabel = meta?.Arch ?? "x86 Win32";
        string compLabel = meta?.Compiler ?? "MSVC";
        PcIntakeManifest? intake = PcGameDeployService.TryReadIntakeManifest(gameDir);
        string? installDir = intake?.InstallDir;
        PortBoilerplateReport? portReport = BuildTelemetryPcPortReport(title, gameDir, slotOverrides);
        double stage5Pct = stage5Step.Percent;

        return new GameCanvasSnapshot
        {
            PlatformId = Id,
            Title = title,
            Subtitle = $"{binaryName} · {engineLabel} · {compLabel} Origin → Semantic C99",
            TotalCodeBytes = totalCode > 0 ? totalCode : authoredBytes,
            StatusBadge = $"{verifiedPct:0.0}% DECOMP · {stage5Pct:0.0}% READY",
            StatusAccentHex = (verifiedPct >= 100.0 && stage5Pct >= 100.0) ? "#10B981" : (verifiedPct > 0 || namedPct > 0 ? "#22C55E" : "#64748B"),
            DataSourceNote = $"{Path.GetRelativePath(gameDir, summaryPath)} ({generated})",
            PcInstallDir = installDir,
            DropdownPctLabel = $"{verifiedPct:0.0}% Decomp · {stage5Pct:0.0}% Ready",
            DropdownPctHex = StageColor(verifiedPct),
            PrimaryPctLabel = $"{verifiedPct:0.0}% Decomp",
            PrimaryPctHex = StageColor(verifiedPct),
            SecondaryPctLabel = $"{stage5Pct:0.0}% Ready",
            SecondaryPctHex = StageColor(stage5Pct),
            PortReport = portReport,
            PlatformStrip =
            [
                new() { Label = "BINARY", Value = $"{binaryName} ({archLabel})", AccentHex = "#6EE7B7" },
                new() { Label = "ENGINE", Value = engineLabel, AccentHex = "#CBD5E1" },
                new() { Label = "VERIFY", Value = hasAbiReport && i686Pass > 0 ? $"Clang x64+i686 ({i686Pass})" : "Semantic C99 (Clang)", AccentHex = "#6EE7B7" },
                new() { Label = "OVERRIDES", Value = $"{oracleOverrides:N0} fns", AccentHex = oracleOverrides > 0 ? "#93C5FD" : "#94A3B8" }
            ],
            PipelineSteps =
            [
                Step("0", "Blackbox & Lift", totalFuncs > 0 ? 100.0 : 0.0, $"{(totalFuncs > 0 ? 100 : 0)}%", $"{binaryName} · {totalFuncs:N0} fns",
                    detailKind: "intake",
                    summaryHeadline: $"{binaryName} ({archLabel}) · {engineLabel} ({compLabel})",
                    summaryNote: "Layer 0 untouched retail PE binary + Stage 0/1 function & module catalog.",
                    metrics:
                    [
                        Metric("Retail Binary", binaryName, $"{archLabel} · {compLabel}", totalFuncs > 0 ? 100.0 : 0.0, "#6EE7B7"),
                        Metric("Catalog Functions", $"{totalFuncs:N0}", $"{studioTotalFuncs:N0} game · {quarantineFuncs:N0} SDK/CRT", 100.0, "#93C5FD"),
                        Metric("Total Code", $"{FormatBytes(totalCode + sdkCodeBytes)}", $"{FormatBytes(totalCode)} game · {FormatBytes(sdkCodeBytes)} SDK", 100.0, "#CBD5E1"),
                        Metric("PE Detour Contract", hookablePct > 0 ? $"{hookablePct:0.0}%" : "N/A", caveCount > 0 ? $"{caveCount:N0} injection caves" : "Optional MinHook metadata", hookablePct > 0 ? hookablePct : null, "#6EE7B7")
                    ]),
                Step("1", "Symbols & SDK", namedPct, $"{namedPct:0.0}%", $"{studioTotalFuncs:N0}/{studioTotalFuncs:N0} · {quarantineFuncs:N0} SDK",
                    detailKind: "symbols",
                    summaryHeadline: $"{namedFuncs:N0} / {totalFuncs:N0} symbols mapped · {quarantineFuncs:N0} SDK/CRT quarantined",
                    summaryNote: "Separates vendor middleware/CRT first, then maps verified engine symbols in symbol_addrs.txt.",
                    metrics:
                    [
                        Metric("Symbols Mapped", $"{namedPct:0.0}%", $"{namedFuncs:N0} of {totalFuncs:N0} catalog symbols", namedPct),
                        Metric("SDK/CRT Quarantined", $"{quarantineFuncs:N0}", $"{quarantinePct:0.0}% of binary quarantined", null, "#10B981"),
                        Metric("Remaining Unnamed", $"{Math.Max(0, totalFuncs - namedFuncs):N0}", "Unverified functions", null, Math.Max(0, totalFuncs - namedFuncs) == 0 ? "#10B981" : "#94A3B8")
                    ]),
                Step("2", "Types & Structs", typesPct, $"{typesPct:0.0}%", $"{recStructs:N0}/{totStructs:N0} structs · {namedFields:N0} flds",
                    detailKind: "types",
                    summaryHeadline: $"{recStructs:N0}/{totStructs:N0} structs · {namedFields:N0}/{totFields:N0} fields · {namedGlobals:N0}/{totGlobals:N0} globals",
                    summaryNote: "Measures typed structs, fields, and named globals across decomp/include/ and config/symbol_addrs.txt.",
                    metrics:
                    [
                        Metric("Structs Recovered", $"{Pct(recStructs, totStructs):0.0}%", $"{recStructs:N0} of {totStructs:N0} structs", Pct(recStructs, totStructs)),
                        Metric("Struct Fields Named", $"{Pct(namedFields, totFields):0.0}%", $"{namedFields:N0} of {totFields:N0} fields", Pct(namedFields, totFields)),
                        Metric("Globals Named", $"{Pct(namedGlobals, totGlobals):0.0}%", $"{namedGlobals:N0} of {totGlobals:N0} globals", Pct(namedGlobals, totGlobals))
                    ]),
                Step("3", "Clean C", c99Pct, $"{c99Pct:0.00}%", $"{authoredFiles:N0} C99 files · {lintFindings} lint",
                    detailKind: "clean_c",
                    summaryHeadline: $"{authoredFiles:N0} authored C99 files ({cleanFiles:N0} clean) · {lintFindings:N0} lint findings",
                    summaryNote: "Pure C99 translation units in decomp/src/game/ verified with semantic_verify.py --strict.",
                    metrics:
                    [
                        Metric("Authored C99 Files", $"{authoredFiles:N0}", $"{cleanFiles:N0} clean · {completeUnits:N0}/{Math.Max(totalUnits, 1):N0} units", c99Pct),
                        Metric("Functions Lifted", $"{cleanCFuncs:N0} / {studioTotalFuncs:N0}", $"{FormatBytes(cleanCBytes)} / {FormatBytes(totalCode)}", rawFuncC99),
                        Metric("Readability Lint", $"{lintFindings:N0}", lintFindings == 0 ? "0 findings" : $"{lintFindings:N0} findings", null, lintFindings == 0 ? "#10B981" : "#F59E0B")
                    ]),
                Step("4", "Clang Verify", verifiedPct, $"{verifiedPct:0.00}%", $"{cleanFiles:N0}/{Math.Max(authoredFiles, 1):N0} ok · {abiMismatches} ABI",
                    detailKind: "verify",
                    summaryHeadline: $"{matchedFuncs:N0} / {studioTotalFuncs:N0} lifted · {oracleOverrides:N0} overrides · {abiMismatches:N0} ABI issues",
                    summaryNote: "Strict Clang (-Wall -Wextra -Werror) compilation, unresolved-extern check, and cross-TU ABI verification.",
                    metrics:
                    [
                        Metric("Verified Code", $"{verifiedPct:0.00}%", $"{FormatBytes(matchedCode)} / {FormatBytes(totalCode)}", verifiedPct),
                        Metric("i686 COFF & ABI", hasAbiReport ? $"{i686Pass:N0}/{authoredFiles:N0} ok" : $"{cleanFiles:N0}/{authoredFiles:N0} ok", $"{abiMismatches:N0} ABI/extern mismatches", null, abiMismatches == 0 ? "#10B981" : "#EF4444"),
                        Metric("Oracle Overrides", $"{oracleOverrides:N0}", shadowMismatches == 0 ? $"{shadowCalls:N0} shadow checks · 0 err" : $"{shadowMismatches:N0} mismatches", null, shadowMismatches == 0 ? "#38BDF8" : "#EF4444")
                    ]),
                stage5Step
            ],
            HeroCards =
            [
                new()
                {
                    Title = "Symbols & Quarantine",
                    Value = $"{namedPct:0.0}%",
                    Subtitle = $"{namedFuncs:N0} / {totalFuncs:N0} symbols mapped",
                    SecondarySubtitle = $"{quarantineFuncs:N0} SDK/CRT quarantined",
                    Percent = namedPct,
                    AccentHex = StageColor(namedPct)
                },
                new()
                {
                    Title = "Semantic Decomp",
                    Value = $"{verifiedPct:0.00}%",
                    Subtitle = $"{matchedFuncs:N0} / {studioTotalFuncs:N0} functions lifted",
                    SecondarySubtitle = $"{FormatBytes(matchedCode)} / {FormatBytes(totalCode)} · {authoredFiles} C files ({cleanFiles} clean)",
                    Percent = verifiedPct,
                    AccentHex = StageColor(verifiedPct)
                },
                new()
                {
                    Title = "Decomp Ready",
                    Value = $"{stage5Pct:0.0}%",
                    Subtitle = stage5Step.Detail,
                    SecondarySubtitle = caveCount > 0 ? $"{oracleOverrides:N0} overrides · {caveCount:N0} PE caves" : $"{oracleOverrides:N0} overrides registered",
                    Percent = stage5Pct,
                    AccentHex = StageColor(stage5Pct)
                }
            ],
            Categories = [],
            ReadabilityRows =
            [
                new() { Label = "Structs recovered", ValueLabel = $"{Pct(recStructs, totStructs):0.0}%", Detail = $"{recStructs:N0} of {totStructs:N0}", Percent = Pct(recStructs, totStructs) },
                new() { Label = "Struct fields named", ValueLabel = $"{Pct(namedFields, totFields):0.0}%", Detail = $"{namedFields:N0} of {totFields:N0}", Percent = Pct(namedFields, totFields) },
                new() { Label = "Field uses named", ValueLabel = $"{Pct(namedFieldUses, fieldUses):0.0}%", Detail = $"{namedFieldUses:N0} of {fieldUses:N0}", Percent = Pct(namedFieldUses, fieldUses) },
                new() { Label = "Authored C99 TUs", ValueLabel = $"{Pct(cleanFiles, Math.Max(authoredFiles, 1)):0.0}%", Detail = $"{cleanFiles} of {authoredFiles} TUs clean", Percent = Pct(cleanFiles, Math.Max(authoredFiles, 1)) }
            ],
            DebtPills =
            [
                new() { Label = "Lint findings", Count = lintFindings },
                new() { Label = "ABI mismatches", Count = abiMismatches },
                new() { Label = "Placeholder params", Count = placeholderParams },
                new() { Label = "Plain casts", Count = plainCasts },
                new() { Label = "Fn-ptr casts", Count = fnPtrCasts },
                new() { Label = "Gotos", Count = gotos },
                new() { Label = "Raw cases", Count = rawCases }
            ],
            Units = units
        };
    }

    private static (int done, int total, double pct) ParseRatio(string raw)
    {
        var m = PairRatioRegex.Match(raw);
        if (!m.Success) return (0, 0, 0);
        int.TryParse(m.Groups[1].Value, out int done);
        int.TryParse(m.Groups[2].Value, out int total);
        double.TryParse(m.Groups[3].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double pct);
        return (done, total, pct);
    }

    private static long GetLong(JsonElement el, string prop, long fallback = 0)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.TryGetInt64(out long n) ? n : fallback;

    private static int GetInt(JsonElement el, string prop, int fallback = 0) => (int)GetLong(el, prop, fallback);

    private static string GetStr(JsonElement el, string prop, string fallback = "")
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? fallback)
            : fallback;

    private sealed record ManifestMeta(string Engine, string Arch, string Compiler);
}
