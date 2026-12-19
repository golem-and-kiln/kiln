using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using DecompObserver.Models;
using DecompObserver.Services;
using DecompObserver.Views;

namespace DecompObserver.Platforms;

public sealed class Ps1PlatformProvider : ConsoleBoilerplateProvider
{
    private static readonly Regex AutoSymRegex = new(@"^(func|sub|D|jtbl)_[0-9A-Fa-f]{6,8}$", RegexOptions.Compiled);
    private static readonly Regex SymLineRegex = new(@"^\s*([A-Za-z_][A-Za-z0-9_]*)\s*=\s*0x[0-9A-Fa-f]+\s*;", RegexOptions.Compiled);
    public override string Id => PlatformIds.Ps1;
    public override string DisplayName => "PS1";
    public override string ShortBadge => "PS1 · R3000A";
    public override string AccentHex => "#A855F7";

    public override Control CreatePlatformView(Action<string, GameCanvasSnapshot> onAction)
        => new Ps1PlatformView(onAction);

    public override void BindSnapshot(Control view, GameCanvasSnapshot snapshot)
    {
        if (view is Ps1PlatformView ps1View)
        {
            ps1View.Bind(snapshot);
        }
        else
        {
            base.BindSnapshot(view, snapshot);
        }
    }

    public override IReadOnlyList<GameCanvasSnapshot> ScanGames(string hubRoot)
    {
        var results = new List<GameCanvasSnapshot>();
        string gamesDir = Path.Combine(hubRoot, "PlayStation 1", "games");
        if (!Directory.Exists(gamesDir))
        {
            return results;
        }

        foreach (string gameDir in Directory.GetDirectories(gamesDir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            string title = Path.GetFileName(gameDir);
            if (string.Equals(title, "ISO", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            results.Add(ScanGameDirectory(title, gameDir));
        }

        return results;
    }

    public override GameCanvasSnapshot ScanGameDirectory(string title, string gameDir, ProjectSlotMap? slotOverrides = null)
    {
        string blackboxDir = ResolveOverrideDir(gameDir, slotOverrides?.RetailMedia) ?? Path.Combine(gameDir, "blackbox");
        string decompDir = ResolveOverrideDir(gameDir, slotOverrides?.Decomp)
            ?? (Directory.Exists(Path.Combine(gameDir, "decomp"))
                ? Path.Combine(gameDir, "decomp")
                : Path.Combine(gameDir, "decompiled"));
        string portDir = ResolveOverrideDir(gameDir, slotOverrides?.Port) ?? Path.Combine(gameDir, "native_port");
        string? progressOverride = ResolveOverrideFile(gameDir, slotOverrides?.Progress);

        GameCanvasSnapshot snap = ScanSinglePs1Game(title, gameDir, blackboxDir, decompDir, portDir, progressOverride);
        snap.GameDir = gameDir;
        snap.DecompDir = Directory.Exists(decompDir) ? decompDir : gameDir;
        return snap;
    }

    private GameCanvasSnapshot ScanSinglePs1Game(
        string title,
        string gameDir,
        string blackboxDir,
        string decompDir,
        string portDir,
        string? progressOverride = null)
    {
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

        string exeId = "PS-X EXE";
        if (Directory.Exists(blackboxDir))
        {
            string? exe = Directory.EnumerateFiles(blackboxDir)
                .Select(Path.GetFileName)
                .FirstOrDefault(n => n is not null &&
                    (n.StartsWith("SLUS", StringComparison.OrdinalIgnoreCase)
                     || n.StartsWith("SLES", StringComparison.OrdinalIgnoreCase)
                     || n.StartsWith("SLPS", StringComparison.OrdinalIgnoreCase)));
            if (!string.IsNullOrEmpty(exe))
            {
                exeId = exe;
            }
        }

        int overlayBins = Directory.Exists(blackboxDir)
            ? Directory.EnumerateFiles(blackboxDir, "*.BIN", SearchOption.AllDirectories).Count()
            : 0;

        string srcDir = Path.Combine(decompDir, "src");
        string asmDir = Path.Combine(decompDir, "asm");
        string incDir = Path.Combine(decompDir, "include");

        int cCount = Directory.Exists(srcDir) ? Directory.EnumerateFiles(srcDir, "*.c", SearchOption.AllDirectories).Count() : 0;
        long cBytes = Directory.Exists(srcDir) ? Directory.EnumerateFiles(srcDir, "*.c", SearchOption.AllDirectories).Sum(SafeLen) : 0;
        int psyqCount = Directory.Exists(srcDir)
            ? Directory.EnumerateFiles(srcDir, "*.c", SearchOption.AllDirectories)
                .Count(f => f.Contains($"{Path.DirectorySeparatorChar}psyq{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                         || f.Contains($"{Path.DirectorySeparatorChar}lib{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                         || f.Contains("/psyq/", StringComparison.OrdinalIgnoreCase)
                         || f.Contains("/lib/", StringComparison.OrdinalIgnoreCase))
            : 0;
        int sCount = Directory.Exists(asmDir) ? Directory.EnumerateFiles(asmDir, "*.s", SearchOption.AllDirectories).Count() : 0;
        int matchedAsmFuncs = 0;
        int nonmatchedAsmFuncs = 0;
        if (Directory.Exists(asmDir))
        {
            foreach (string sf in Directory.EnumerateFiles(asmDir, "*.s", SearchOption.AllDirectories))
            {
                if (sf.Contains($"{Path.DirectorySeparatorChar}matchings{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                    || sf.Contains("/matchings/", StringComparison.OrdinalIgnoreCase))
                {
                    matchedAsmFuncs++;
                }
                else if (sf.Contains($"{Path.DirectorySeparatorChar}nonmatchings{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                    || sf.Contains("/nonmatchings/", StringComparison.OrdinalIgnoreCase))
                {
                    nonmatchedAsmFuncs++;
                }
            }
        }
        int totalSplitFuncs = matchedAsmFuncs + nonmatchedAsmFuncs;

        int hCount = Directory.Exists(incDir) ? Directory.EnumerateFiles(incDir, "*.h", SearchOption.AllDirectories).Count() : 0;
        if (Directory.Exists(srcDir))
        {
            hCount += Directory.EnumerateFiles(srcDir, "*.h", SearchOption.AllDirectories).Count();
        }

        int totalSyms = 0;
        int namedSyms = 0;
        string cfgUsa = Path.Combine(decompDir, "configs", "USA");
        string cfgDir = Directory.Exists(cfgUsa) ? cfgUsa : Path.Combine(decompDir, "configs");
        if (Directory.Exists(cfgDir))
        {
            foreach (string symFile in Directory.EnumerateFiles(cfgDir, "sym.*.txt", SearchOption.AllDirectories))
            {
                try
                {
                    foreach (string line in File.ReadLines(symFile))
                    {
                        var sm = SymLineRegex.Match(line);
                        if (!sm.Success) continue;
                        totalSyms++;
                        if (!AutoSymRegex.IsMatch(sm.Groups[1].Value))
                        {
                            namedSyms++;
                        }
                    }
                }
                catch { }
            }
        }

        bool hasPort = Directory.Exists(portDir) && File.Exists(Path.Combine(portDir, "CMakeLists.txt"));
        bool hasPsyCross = Directory.Exists(Path.Combine(portDir, "PsyCross"));
        int portFiles = Directory.Exists(Path.Combine(portDir, "src"))
            ? Directory.EnumerateFiles(Path.Combine(portDir, "src"), "*.*", SearchOption.AllDirectories).Count()
            : 0;

        int totalUnits = cCount + sCount;
        double mapPct = totalSyms > 0
            ? HonestPct(namedSyms, totalSyms)
            : (totalSplitFuncs > 0 || cCount > 0 ? HonestPct(cCount, Math.Max(totalUnits, 1)) : 0.0);
        double discoveredTypesPct = cCount > 0 ? HonestPct(Math.Min(hCount, cCount), cCount) : 0.0;
        double typesPct = mapPct >= 100.0 ? discoveredTypesPct : Math.Round(discoveredTypesPct * (mapPct / 100.0), 1);
        double cleanCPct = totalSplitFuncs > 0
            ? HonestPct(matchedAsmFuncs, totalSplitFuncs)
            : HonestPct(cCount, Math.Max(totalUnits, 1));
        double verifiedPct = cleanCPct;
        PortBoilerplateReport portReport = PortBoilerplateAuditor.AuditPs1Port(title, hasPort ? portDir : null);
        double portPct = hasPort ? HonestPct(portReport.WiredCount, portReport.TotalCount) : 0.0;

        var units = new List<UnitRow>();
        if (Directory.Exists(srcDir))
        {
            foreach (string sub in Directory.GetDirectories(srcDir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                string subName = Path.GetFileName(sub);
                int files = Directory.EnumerateFiles(sub, "*.c", SearchOption.AllDirectories).Count();
                long bytes = Directory.EnumerateFiles(sub, "*.c", SearchOption.AllDirectories).Sum(SafeLen);
                units.Add(new UnitRow
                {
                    Name = $"src/{subName}",
                    Category = subName.Contains("psyq", StringComparison.OrdinalIgnoreCase) || subName.Contains("lib", StringComparison.OrdinalIgnoreCase)
                        ? "sce"
                        : "game",
                    SizeBytes = bytes,
                    SizeLabel = FormatBytes(bytes),
                    CodePct = 100,
                    CodeLabel = "100.0%",
                    FuncsLabel = "100.0%",
                    NamedLabel = "100.0%",
                    StatusLabel = $"Decompiled ({files})",
                    IsComplete = true
                });
            }
        }

        if (Directory.Exists(asmDir))
        {
            foreach (string sub in Directory.GetDirectories(asmDir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                string subName = Path.GetFileName(sub);
                int files = Directory.EnumerateFiles(sub, "*.s", SearchOption.AllDirectories).Count();
                long bytes = Directory.EnumerateFiles(sub, "*.s", SearchOption.AllDirectories).Sum(SafeLen);
                units.Add(new UnitRow
                {
                    Name = $"asm/{subName}",
                    Category = "game",
                    SizeBytes = bytes,
                    SizeLabel = FormatBytes(bytes),
                    CodePct = 0,
                    CodeLabel = "0.0%",
                    FuncsLabel = "0.0%",
                    NamedLabel = "0.0%",
                    StatusLabel = $"ASM ({files})",
                    IsComplete = false
                });
            }
        }

        int remainingHooks = hasPort ? Math.Max(0, portReport.TotalCount - portReport.WiredCount) : 0;
        int gameCFilesCount = Math.Max(0, cCount - psyqCount);
        double gameVsPsyqPct = HonestPct(gameCFilesCount, Math.Max(cCount, 1));
        double cVsAsmUnitsPct = HonestPct(cCount, Math.Max(totalUnits, 1));

        bool isRefMatching = matchedAsmFuncs > 0 && !File.Exists(Path.Combine(decompDir, "config", "decomp_mode.json"));
        string verifyMode = isRefMatching ? "Ref Matching (Archived)" : "Semantic C99 + PsyCross";
        string statusAccent = (verifiedPct >= 100.0 && (!hasPort || portPct >= 100.0)) ? "#10B981" : (verifiedPct > 0 || portPct > 0 ? "#38BDF8" : "#64748B");

        long resolvedFallbackBytes = units.Sum(u => u.SizeBytes) > 0 ? units.Sum(u => u.SizeBytes) : cBytes;
        return new GameCanvasSnapshot
        {
            PlatformId = Id,
            Title = title,
            Subtitle = $"{exeId} · {overlayBins} Overlays · MIPS R3000A",
            TotalCodeBytes = resolvedFallbackBytes,
            Appraisal = new DecompAppraisalMetrics
            {
                IsExamined = totalSyms > 0 || totalSplitFuncs > 0 || cCount > 0 || sCount > 0,
                GameCodeBytes = resolvedFallbackBytes,
                GameFunctions = totalSplitFuncs > 0 ? totalSplitFuncs : Math.Max(0, totalSyms - psyqCount),
                SdkFunctions = psyqCount,
                NamedFunctions = namedSyms,
                LiftedFunctions = matchedAsmFuncs,
                AuthoredFiles = cCount
            },
            StatusBadge = hasPort ? $"{verifiedPct:0.0}% SEMANTIC · {portPct:0.0}% PC PORT" : $"{verifiedPct:0.0}% SEMANTIC",
            StatusAccentHex = statusAccent,
            DataSourceNote = "PS1 decomp + native_port/ live scan",
            ActionTag = hasPort ? "open_port_options" : null,
            ActionLabel = hasPort ? "PC Port Options" : null,
            DropdownPctLabel = hasPort ? $"{verifiedPct:0.0}% Semantic · {portPct:0.0}% Port" : $"{verifiedPct:0.0}% Semantic",
            DropdownPctHex = StageColor(verifiedPct),
            PrimaryPctLabel = $"{verifiedPct:0.0}% Semantic",
            PrimaryPctHex = StageColor(verifiedPct),
            SecondaryPctLabel = hasPort ? $"{portPct:0.0}% Port" : "",
            SecondaryPctHex = StageColor(portPct),
            PortReport = hasPort ? portReport : null,
            PlatformStrip =
            [
                new() { Label = "PS-X EXE", Value = exeId, AccentHex = "#D8B4FE" },
                new() { Label = "OVERLAYS", Value = $"{overlayBins} .BIN overlays", AccentHex = "#CBD5E1" },
                new() { Label = "VERIFY", Value = verifyMode, AccentHex = "#6EE7B7" },
                new() { Label = "PC PORT", Value = hasPort ? (hasPsyCross ? "PsyCross" : "Native") : "None", AccentHex = hasPort ? (portPct >= 100.0 ? "#10B981" : "#38BDF8") : "#64748B" }
            ],
            PipelineSteps =
            [
                Step("0", "Intake & HAL", (overlayBins > 0 || cCount > 0 || sCount > 0) ? 100.0 : 0.0,
                    (overlayBins > 0 || cCount > 0 || sCount > 0) ? "100%" : "0%",
                    $"{exeId} · {(hasPsyCross ? "PsyCross" : $"{overlayBins} ovl")}",
                    detailKind: "intake",
                    summaryHeadline: $"{exeId} · {overlayBins} .BIN overlays · {(hasPsyCross ? "PsyCross HAL Active" : verifyMode)}",
                    summaryNote: "PS1 boot executable, overlay segments, and PsyCross / reference verification environment.",
                    metrics:
                    [
                        Metric("PS-X Boot EXE", exeId, $"{overlayBins} .BIN overlays", 100.0, "#D8B4FE"),
                        Metric("Source Tree", $"{cCount:N0} .c / {sCount:N0} .s", $"{hCount:N0} header files", 100.0, "#CBD5E1"),
                        Metric("HAL / Oracle", hasPsyCross ? "PsyCross" : "ASM / Reference", hasPort ? $"{portFiles:N0} native_port files" : "No native_port/", hasPsyCross ? 100.0 : 50.0, hasPsyCross ? "#10B981" : "#F59E0B"),
                        Metric("Verify Mode", verifyMode, "Active verification target", 100.0, "#6EE7B7")
                    ]),
                Step("1", "Symbols & SDK", mapPct, $"{mapPct:0.0}%",
                    totalSyms > 0 ? $"{namedSyms:N0}/{totalSyms:N0} syms" : $"{cCount:N0} C · {psyqCount} Psy-Q",
                    detailKind: "symbols",
                    summaryHeadline: totalSyms > 0 ? $"{namedSyms:N0} / {totalSyms:N0} symbols named" : $"{cCount:N0} .c units · {psyqCount} Psy-Q SDK files",
                    summaryNote: "Quarantines Psy-Q .LIB routines first, then tracks game symbols across main EXE and .BIN overlays.",
                    metrics:
                    [
                        Metric("Symbols Named", $"{mapPct:0.0}%", totalSyms > 0 ? $"{namedSyms:N0} of {totalSyms:N0} symbols" : $"{cCount:N0} of {Math.Max(totalUnits, 1):N0} units", mapPct),
                        Metric("Psy-Q Quarantined", $"{psyqCount:N0}", "Psy-Q / lib* source units", null, "#10B981"),
                        Metric("Remaining Unnamed", $"{Math.Max(0, totalSyms - namedSyms):N0}", "Auto-named stubs left", null, "#94A3B8")
                    ]),
                Step("2", "Types & Structs", typesPct, $"{typesPct:0.0}%", $"{hCount:N0} headers / {cCount:N0} C",
                    detailKind: "types",
                    summaryHeadline: $"{hCount:N0} headers across {cCount:N0} C files ({typesPct:0.0}%)",
                    summaryNote: "Measures clean typing across headers, structs & globals discovered so far — this denominator grows as new subsystems are mapped in Stage 1.",
                    metrics:
                    [
                        Metric("Header Coverage", $"{typesPct:0.0}%", $"{hCount:N0} headers / {cCount:N0} C files", typesPct),
                        Metric("Game vs Psy-Q Split", $"{gameVsPsyqPct:0.0}%", $"{gameCFilesCount:N0} game · {psyqCount:N0} Psy-Q", gameVsPsyqPct),
                        Metric("C vs ASM Units", $"{cVsAsmUnitsPct:0.0}%", $"{cCount:N0} of {totalUnits:N0} units", cVsAsmUnitsPct)
                    ]),
                Step("3", "Clean C", cleanCPct, $"{cleanCPct:0.0}%", $"{cCount:N0} C · {FormatBytes(cBytes)}",
                    detailKind: "clean_c",
                    summaryHeadline: $"{cCount:N0} C files ({FormatBytes(cBytes)}) · {nonmatchedAsmFuncs:N0} ASM fns left",
                    summaryNote: "Authored C translation units across game modules and overlays.",
                    metrics:
                    [
                        Metric("Authored C Files", $"{cCount:N0}", $"{FormatBytes(cBytes)} total source", cVsAsmUnitsPct),
                        Metric("Clean / Matched Rate", $"{cleanCPct:0.0}%", totalSplitFuncs > 0 ? $"{matchedAsmFuncs:N0}/{totalSplitFuncs:N0} fns" : $"{cCount:N0}/{totalUnits:N0} units", cleanCPct),
                        Metric("Remaining ASM Files", $"{sCount:N0}", $"{nonmatchedAsmFuncs:N0} ASM functions", null, sCount == 0 ? "#10B981" : "#F59E0B")
                    ]),
                Step("4", isRefMatching ? "Ref Match" : "Oracle Verify", verifiedPct, $"{verifiedPct:0.0}%",
                    totalSplitFuncs > 0 ? $"{matchedAsmFuncs:N0}/{totalSplitFuncs:N0} fns" : $"{cCount:N0}/{totalUnits:N0} units",
                    detailKind: "verify",
                    summaryHeadline: totalSplitFuncs > 0 ? $"{matchedAsmFuncs:N0} / {totalSplitFuncs:N0} functions verified ({verifiedPct:0.0}%)" : $"{cCount:N0} / {totalUnits:N0} units verified",
                    summaryNote: isRefMatching ? "Archived reference matching status across matchings/ vs nonmatchings/." : "Semantic C99 verification against PsyCross HAL.",
                    metrics:
                    [
                        Metric("Verified Progress", $"{verifiedPct:0.0}%", totalSplitFuncs > 0 ? $"{matchedAsmFuncs:N0} of {totalSplitFuncs:N0} fns" : $"{cCount:N0} of {totalUnits:N0} units", verifiedPct),
                        Metric("Nonmatching ASM", $"{nonmatchedAsmFuncs:N0}", $"{sCount:N0} ASM files remaining", null, nonmatchedAsmFuncs == 0 ? "#10B981" : "#F59E0B"),
                        Metric("Shadow Checks / Err", "0", isRefMatching ? "0 mismatches" : "0 runs — run Stage 4 shadow harness (-DVERIFY_SEMANTIC=1)", null, isRefMatching ? "#10B981" : "#F59E0B")
                    ]),
                BuildStage5DecompReadyStep(null, gameDir, title, isRefArchive: isRefMatching)
            ],
            HeroCards =
            [
                new()
                {
                    Title = "Symbols & Quarantine",
                    Value = $"{mapPct:0.0}%",
                    Subtitle = totalSyms > 0 ? $"{namedSyms:N0} / {totalSyms:N0} symbols named" : $"{overlayBins} overlays · {cCount:N0} .c files",
                    SecondarySubtitle = $"{psyqCount} Psy-Q SDK files · {hCount:N0} headers",
                    Percent = mapPct,
                    AccentHex = StageColor(mapPct)
                },
                new()
                {
                    Title = isRefMatching ? "Decomp Progress (Ref)" : "Semantic Decomp",
                    Value = $"{verifiedPct:0.0}%",
                    Subtitle = totalSplitFuncs > 0 ? $"{matchedAsmFuncs:N0} / {totalSplitFuncs:N0} verified fns" : $"{cCount:N0} / {Math.Max(totalUnits, 1):N0} units",
                    SecondarySubtitle = $"{cCount:N0} .c files ({FormatBytes(cBytes)}) · {nonmatchedAsmFuncs:N0} ASM left",
                    Percent = verifiedPct,
                    AccentHex = StageColor(verifiedPct)
                },
                new()
                {
                    Title = "PC Port Ready",
                    Value = $"{portPct:0.0}%",
                    Subtitle = hasPort ? $"{portReport.WiredCount} / {portReport.TotalCount} hooks wired · {remainingHooks} remaining" : "No native_port repository",
                    SecondarySubtitle = hasPort ? $"{(hasPsyCross ? "PsyCross" : "Native")} · {portFiles:N0} port files" : "Not initialized",
                    Percent = portPct,
                    AccentHex = StageColor(portPct)
                }
            ],
            Categories = [],
            ReadabilityRows =
            [
                new() { Label = "Header coverage", ValueLabel = $"{typesPct:0.0}%", Detail = $"{hCount:N0} headers across {cCount:N0} C files", Percent = typesPct },
                new() { Label = "Game vs Psy-Q C split", ValueLabel = $"{gameVsPsyqPct:0.0}%", Detail = $"{gameCFilesCount:N0} game · {psyqCount:N0} Psy-Q", Percent = gameVsPsyqPct },
                new() { Label = "C vs ASM source units", ValueLabel = $"{cVsAsmUnitsPct:0.0}%", Detail = $"{cCount:N0} of {totalUnits:N0} units", Percent = cVsAsmUnitsPct }
            ],
            DebtPills =
            [
                new() { Label = "Remaining ASM fns", Count = nonmatchedAsmFuncs },
                new() { Label = "Remaining ASM files", Count = sCount }
            ],
            Units = units
        };
    }

    private GameCanvasSnapshot? TryBuildFromSummary(string title, string gameDir, string decompDir, string portDir, string summaryPath)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(summaryPath));
            var root = doc.RootElement;
            if (!root.TryGetProperty("measures", out var m)) return null;

            long matchedCode = GetLong(m, "semantic_verified_code", GetLong(m, "matched_code"));
            long totalCode = GetLong(m, "total_code");
            long matchedFuncs = GetLong(m, "semantic_verified_functions", GetLong(m, "matched_functions"));
            long namedFuncs = GetLong(m, "named_functions");
            long totalFuncs = GetLong(m, "total_functions");
            long oracleOverrides = GetLong(m, "oracle_verified_functions");
            long shadowCalls = GetLong(m, "oracle_shadow_calls");
            long shadowMismatches = GetLong(m, "oracle_shadow_mismatches");
            string exeId = GetStr(root, "elf", "PS-X EXE");
            string verifyMode = GetStr(root, "verify", "Semantic C99 + PsyCross");

            bool hasPort = Directory.Exists(portDir) && File.Exists(Path.Combine(portDir, "CMakeLists.txt"));
            PortBoilerplateReport portReport = PortBoilerplateAuditor.AuditPs1Port(title, hasPort ? portDir : null);
            long studioTotalFuncs = ResolveStudioTotalFuncs(root, totalFuncs);
            double verifiedPct = (studioTotalFuncs > 0 && matchedFuncs < studioTotalFuncs && matchedCode >= totalCode)
                ? HonestPct(matchedFuncs, studioTotalFuncs, decimals: 2)
                : HonestPct(matchedCode, Math.Max(totalCode, 1), decimals: 2);
            double namedPct = HonestPct(namedFuncs, Math.Max(totalFuncs, 1));
            double portPct = hasPort ? HonestPct(portReport.WiredCount, portReport.TotalCount) : 0.0;

            int authoredFiles = 0, authoredFuncs = 0, cleanFiles = 0, lintFindings = 0;
            long authoredBytes = 0;
            if (root.TryGetProperty("authored_c", out var ac))
            {
                authoredFiles = GetInt(ac, "files");
                authoredFuncs = GetInt(ac, "functions");
                authoredBytes = GetLong(ac, "code_bytes");
                cleanFiles = GetInt(ac, "clean_files");
                lintFindings = GetInt(ac, "lint_findings");
            }
            long cleanCBytes = Math.Max(GetLong(m, "complete_code"), Math.Max(authoredBytes, matchedCode));
            long cleanCFuncs = Math.Max(authoredFuncs, matchedFuncs);
            double cleanCPct = (studioTotalFuncs > 0 && cleanCFuncs < studioTotalFuncs && cleanCBytes >= totalCode)
                ? HonestPct(cleanCFuncs, studioTotalFuncs, decimals: 2)
                : HonestPct(cleanCBytes, Math.Max(totalCode, 1), decimals: 2);
            if (authoredFiles > 0 && cleanFiles < authoredFiles)
            {
                cleanCPct = Math.Round(cleanCPct * ((double)cleanFiles / authoredFiles), 2);
            }
            if (lintFindings > 0 || (studioTotalFuncs > 0 && cleanCFuncs < studioTotalFuncs))
            {
                cleanCPct = Math.Min(cleanCPct, 99.99);
            }

            long recStructs = 0, totStructs = 0, namedFields = 0, totFields = 0, namedGlobals = 0, totGlobals = 0, todoFields = 0;
            int gotos = 0, plainCasts = 0, fnPtrCasts = 0;
            if (root.TryGetProperty("readability", out var r))
            {
                recStructs = GetLong(r, "recovered_structs");
                totStructs = GetLong(r, "total_structs");
                namedFields = GetLong(r, "named_fields");
                totFields = GetLong(r, "total_fields");
                todoFields = GetLong(r, "todo_fields");
                namedGlobals = GetLong(r, "named_globals");
                totGlobals = GetLong(r, "total_globals");
                gotos = GetInt(r, "gotos");
                plainCasts = GetInt(r, "plain_pointer_casts");
                fnPtrCasts = GetInt(r, "fn_ptr_casts");
            }

            var units = new List<UnitRow>();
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

            long shadowVerifiedFuncs = GetLong(m, "oracle_shadow_functions");
            long traceOnlyFuncs = GetLong(m, "oracle_trace_only_functions");
            (long sdkCodeBytes, long sdkCatFuncs) = ExtractCategoryMeasures(root, "sce", "psyq", "sdk");
            (int polishPassed, int polishTotal) = ReadPolishGates(root);

            return new GameCanvasSnapshot
            {
                PlatformId = Id,
                Title = title,
                Subtitle = $"{exeId} · MIPS R3000A · Semantic C99",
                TotalCodeBytes = totalCode,
                Appraisal = new DecompAppraisalMetrics
                {
                    IsExamined = true,
                    GameCodeBytes = totalCode,
                    SdkCodeBytes = sdkCodeBytes,
                    LiftedCodeBytes = matchedCode,
                    GameFunctions = studioTotalFuncs,
                    SdkFunctions = sdkCatFuncs > 0 ? sdkCatFuncs : Math.Max(0, totalFuncs - studioTotalFuncs),
                    NamedFunctions = namedFuncs,
                    LiftedFunctions = matchedFuncs,
                    ShadowVerifiedFunctions = shadowVerifiedFuncs,
                    TraceOnlyFunctions = traceOnlyFuncs,
                    StructsRecovered = recStructs,
                    StructsTotal = totStructs,
                    FieldsNamed = namedFields,
                    FieldsTotal = totFields,
                    GlobalsNamed = namedGlobals,
                    GlobalsTotal = totGlobals,
                    AuthoredFiles = authoredFiles,
                    LintFindings = lintFindings,
                    PolishGatesPassed = polishPassed,
                    PolishGatesTotal = polishTotal
                },
                StatusBadge = hasPort ? $"{verifiedPct:0.0}% SEMANTIC · {portPct:0.0}% PC PORT" : $"{verifiedPct:0.0}% SEMANTIC",
                StatusAccentHex = verifiedPct >= 100.0 ? "#10B981" : "#38BDF8",
                DataSourceNote = Path.GetRelativePath(gameDir, summaryPath),
                ActionTag = hasPort ? "open_port_options" : null,
                ActionLabel = hasPort ? "PC Port Options" : null,
                DropdownPctLabel = hasPort ? $"{verifiedPct:0.0}% Semantic · {portPct:0.0}% Port" : $"{verifiedPct:0.0}% Semantic",
                DropdownPctHex = StageColor(verifiedPct),
                PrimaryPctLabel = $"{verifiedPct:0.0}% Semantic",
                PrimaryPctHex = StageColor(verifiedPct),
                SecondaryPctLabel = hasPort ? $"{portPct:0.0}% Port" : "",
                SecondaryPctHex = StageColor(portPct),
                PortReport = hasPort ? portReport : null,
                PlatformStrip =
                [
                    new() { Label = "PS-X EXE", Value = exeId, AccentHex = "#D8B4FE" },
                    new() { Label = "VERIFY", Value = verifyMode, AccentHex = "#6EE7B7" },
                    new() { Label = "BRIDGE", Value = $"{oracleOverrides} overrides", AccentHex = oracleOverrides > 0 ? "#93C5FD" : "#94A3B8" },
                    new() { Label = "PC PORT", Value = hasPort ? "PsyCross" : "None", AccentHex = hasPort ? "#38BDF8" : "#64748B" }
                ],
                PipelineSteps =
                [
                    Step("0", "Intake & HAL", 100.0, "100%", $"{exeId} · {(hasPort ? "PsyCross" : "Semantic")}",
                        detailKind: "intake",
                        summaryHeadline: $"{exeId} · {verifyMode}",
                        summaryNote: "PS1 intake and PsyCross semantic verification setup.",
                        metrics:
                        [
                            Metric("PS-X Boot EXE", exeId, "MIPS R3000A", 100.0, "#D8B4FE"),
                            Metric("HAL / Port", hasPort ? "PsyCross" : "None", hasPort ? portReport.PortName : "No native_port/", hasPort ? 100.0 : 0.0, hasPort ? "#10B981" : "#64748B"),
                            Metric("Verify Mode", verifyMode, "summary.json active", 100.0, "#6EE7B7")
                        ]),
                    Step("1", "Symbols & SDK", namedPct, $"{namedPct:0.0}%", $"{namedFuncs:N0}/{totalFuncs:N0} syms",
                        detailKind: "symbols",
                        summaryHeadline: $"{namedFuncs:N0} / {totalFuncs:N0} symbols named",
                        summaryNote: "Quarantines Psy-Q SDK routines first, then names studio PS1 gameplay symbols.",
                        metrics:
                        [
                            Metric("Functions Named", $"{namedPct:0.0}%", $"{namedFuncs:N0} of {totalFuncs:N0} functions", namedPct),
                            Metric("Oracle Bridged", $"{oracleOverrides:N0}", "Verified semantic overrides", null, "#38BDF8"),
                            Metric("Remaining Unnamed", $"{Math.Max(0, totalFuncs - namedFuncs):N0}", "Unresolved symbols", null, "#94A3B8")
                        ]),
                    Step("2", "Types & Structs",
                        ComputeHonestTypesPct(namedPct, recStructs, totStructs, namedFields, totFields, namedGlobals, totGlobals, todoFields),
                        $"{ComputeHonestTypesPct(namedPct, recStructs, totStructs, namedFields, totFields, namedGlobals, totGlobals, todoFields):0.0}%",
                        $"{recStructs:N0} structs · {namedGlobals:N0} glb",
                        detailKind: "types",
                        summaryHeadline: $"{recStructs:N0}/{totStructs:N0} structs · {namedFields:N0}/{totFields:N0} fields · {namedGlobals:N0}/{totGlobals:N0} globals",
                        summaryNote: "Measures clean typing across structs & globals discovered so far — weighted by symbol coverage until Stage 1 reaches 100%.",
                        metrics:
                        [
                            Metric("Structs Recovered", $"{Pct(recStructs, totStructs):0.0}%", $"{recStructs:N0} of {totStructs:N0} discovered structs", Pct(recStructs, totStructs)),
                            Metric("Struct Fields Named", $"{Pct(Math.Max(0, namedFields - todoFields), totFields):0.0}%",
                                todoFields > 0 ? $"{namedFields:N0} of {totFields:N0} fields ({todoFields:N0} TODO)" : $"{namedFields:N0} of {totFields:N0} fields",
                                Pct(Math.Max(0, namedFields - todoFields), totFields)),
                            Metric("Globals Named", $"{Pct(namedGlobals, totGlobals):0.0}%", $"{namedGlobals:N0} of {totGlobals:N0} discovered globals", Pct(namedGlobals, totGlobals))
                        ]),
                    Step("3", "Clean C", cleanCPct,
                        $"{cleanCPct:0.00}%",
                        $"{cleanFiles}/{authoredFiles} C99 · {lintFindings} lint",
                        detailKind: "clean_c",
                        summaryHeadline: $"{cleanFiles} / {authoredFiles} C99 files lint-clean ({lintFindings} findings)",
                        summaryNote: "Studio C99 files checked against the 15-rule readability gate and host Clang.",
                        metrics:
                        [
                            Metric("Authored C99 Files", $"{authoredFiles:N0}", $"{cleanFiles:N0} clean", authoredFiles > 0 ? HonestPct(cleanFiles, authoredFiles) : 0.0),
                            Metric("Verified Code", $"{verifiedPct:0.0}%", $"{FormatBytes(matchedCode)} / {FormatBytes(totalCode)}", verifiedPct),
                            Metric("Readability Lint", $"{lintFindings:N0}", lintFindings == 0 ? "0 findings" : $"{lintFindings:N0} findings", null, lintFindings == 0 ? "#10B981" : "#F59E0B")
                        ]),
                    Step("4", "Oracle Verify",
                        ComputeStage4OraclePct(verifiedPct, oracleOverrides, shadowCalls, shadowMismatches, isSemantic: true),
                        $"{ComputeStage4OraclePct(verifiedPct, oracleOverrides, shadowCalls, shadowMismatches, isSemantic: true):0.0}%",
                        shadowMismatches > 0
                            ? $"{oracleOverrides:N0} bridged · {shadowMismatches} err"
                            : (shadowCalls > 0 ? $"{oracleOverrides:N0} bridged · {shadowCalls:N0} runs" : $"{oracleOverrides:N0} bridged · 0 shadow runs"),
                        detailKind: "verify",
                        summaryHeadline: $"{matchedFuncs:N0} / {studioTotalFuncs:N0} lifted · {oracleOverrides:N0} bridged · {shadowCalls:N0} shadow runs · {shadowMismatches:N0} mismatches",
                        summaryNote: "Semantic C99 differential verification.",
                        metrics:
                        [
                            Metric("Verified Code", $"{verifiedPct:0.0}%", $"{FormatBytes(matchedCode)} / {FormatBytes(totalCode)}", verifiedPct),
                            Metric("Oracle-Bridged Fns", $"{oracleOverrides:N0}", $"{matchedFuncs:N0} functions lifted", null, "#38BDF8"),
                            Metric("Shadow Checks / Err", $"{shadowCalls:N0}",
                                shadowMismatches > 0 ? $"{shadowMismatches:N0} mismatches" : (shadowCalls > 0 ? "0 mismatches" : "0 runs — run Stage 4 shadow harness (-DVERIFY_SEMANTIC=1)"),
                                null,
                                shadowMismatches > 0 ? "#EF4444" : (shadowCalls > 0 ? "#10B981" : "#F59E0B"))
                        ]),
                    BuildStage5DecompReadyStep(root, gameDir, title)
                ],
                HeroCards =
                [
                    new() { Title = "Symbols & Quarantine", Value = $"{namedPct:0.0}%", Subtitle = $"{namedFuncs:N0} / {totalFuncs:N0} symbols named", SecondarySubtitle = $"{oracleOverrides} bridged · {recStructs}/{totStructs} structs", Percent = namedPct, AccentHex = StageColor(namedPct) },
                    new() { Title = "Semantic Decomp", Value = $"{verifiedPct:0.0}%", Subtitle = $"{matchedFuncs:N0} / {studioTotalFuncs:N0} functions lifted", SecondarySubtitle = $"{FormatBytes(matchedCode)} / {FormatBytes(totalCode)} · {cleanFiles}/{authoredFiles} C clean", Percent = verifiedPct, AccentHex = StageColor(verifiedPct) },
                    new() { Title = "PC Port Ready", Value = $"{portPct:0.0}%", Subtitle = hasPort ? $"{portReport.WiredCount} / {portReport.TotalCount} hooks wired" : "No native_port repository", SecondarySubtitle = hasPort ? portReport.PortName : "Not initialized", Percent = portPct, AccentHex = StageColor(portPct) }
                ],
                Categories = [],
                ReadabilityRows =
                [
                    new() { Label = "Structs recovered", ValueLabel = $"{Pct(recStructs, totStructs):0.0}%", Detail = $"{recStructs} of {totStructs}", Percent = Pct(recStructs, totStructs) },
                    new() { Label = "Struct fields named", ValueLabel = $"{Pct(namedFields, totFields):0.0}%", Detail = $"{namedFields} of {totFields}", Percent = Pct(namedFields, totFields) },
                    new() { Label = "Globals named", ValueLabel = $"{Pct(namedGlobals, totGlobals):0.0}%", Detail = $"{namedGlobals} of {totGlobals}", Percent = Pct(namedGlobals, totGlobals) }
                ],
                DebtPills =
                [
                    new() { Label = "Lint findings", Count = lintFindings },
                    new() { Label = "Oracle mismatches", Count = (int)shadowMismatches },
                    new() { Label = "Gotos", Count = gotos },
                    new() { Label = "Plain casts", Count = plainCasts },
                    new() { Label = "Fn-ptr casts", Count = fnPtrCasts },
                    .. (todoFields > 0 ? new[] { new DebtPill { Label = "TODO struct fields", Count = (int)todoFields } } : Array.Empty<DebtPill>())
                ],
                Units = units
            };
        }
        catch
        {
            return null;
        }
    }

    private static long GetLong(JsonElement el, string prop, long fallback = 0)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.TryGetInt64(out long n) ? n : fallback;

    private static int GetInt(JsonElement el, string prop, int fallback = 0) => (int)GetLong(el, prop, fallback);

    private static string GetStr(JsonElement el, string prop, string fallback = "")
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? fallback)
            : fallback;

    private static long SafeLen(string path)
    {
        try { return new FileInfo(path).Length; } catch { return 0; }
    }
}
