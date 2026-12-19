using System.Text.Json;
using Avalonia.Controls;
using DecompObserver.Models;
using DecompObserver.Services;
using DecompObserver.Views;

namespace DecompObserver.Platforms;

public sealed class N64PlatformProvider : ConsoleBoilerplateProvider
{
    private static readonly HashSet<string> SkipFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "docs", "utilities", "iso", "games"
    };

    public override string Id => PlatformIds.N64;
    public override string DisplayName => "N64";
    public override string ShortBadge => "N64 · VR4300";
    public override string AccentHex => "#EF4444";

    public override Control CreatePlatformView(Action<string, GameCanvasSnapshot> onAction)
        => new N64PlatformView(onAction);

    public override void BindSnapshot(Control view, GameCanvasSnapshot snapshot)
    {
        if (view is N64PlatformView n64View)
        {
            n64View.Bind(snapshot);
        }
        else
        {
            base.BindSnapshot(view, snapshot);
        }
    }

    public override IReadOnlyList<GameCanvasSnapshot> ScanGames(string hubRoot)
    {
        var results = new List<GameCanvasSnapshot>();
        string n64Root = Directory.Exists(Path.Combine(hubRoot, "Nintedo 64"))
            ? Path.Combine(hubRoot, "Nintedo 64")
            : Path.Combine(hubRoot, "Nintendo 64");
        if (!Directory.Exists(n64Root))
        {
            return results;
        }

        var candidateDirs = new List<string>();
        foreach (string dir in Directory.GetDirectories(n64Root))
        {
            string name = Path.GetFileName(dir);
            if (SkipFolders.Contains(name))
            {
                if (string.Equals(name, "games", StringComparison.OrdinalIgnoreCase))
                {
                    candidateDirs.AddRange(Directory.GetDirectories(dir));
                }
                continue;
            }
            candidateDirs.Add(dir);
        }

        foreach (string gameDir in candidateDirs.OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            results.Add(ScanGameDirectory(Path.GetFileName(gameDir), gameDir));
        }

        return results;
    }

    public override GameCanvasSnapshot ScanGameDirectory(string title, string gameDir, ProjectSlotMap? slotOverrides = null)
    {
        string decompDir = ResolveOverrideDir(gameDir, slotOverrides?.Decomp)
            ?? (Directory.Exists(Path.Combine(gameDir, "decomp")) ? Path.Combine(gameDir, "decomp") : gameDir);
        string recompDir = ResolveOverrideDir(gameDir, slotOverrides?.Recomp)
            ?? Path.Combine(gameDir, "recomp");
        string? portDir = ResolveOverrideDir(gameDir, slotOverrides?.Port);
        string? progressOverride = ResolveOverrideFile(gameDir, slotOverrides?.Progress);

        GameCanvasSnapshot snap = ScanSingleGame(title, gameDir, decompDir, recompDir, portDir, progressOverride);
        snap.GameDir = gameDir;
        snap.DecompDir = decompDir;
        snap.RecompDir = Directory.Exists(recompDir) ? recompDir : null;
        return snap;
    }

    private GameCanvasSnapshot ScanSingleGame(
        string title,
        string gameDir,
        string decompDir,
        string recompDir,
        string? portOverrideDir = null,
        string? progressOverride = null)
    {
        string recompSrc = Path.Combine(recompDir, "src");
        int recompFileCount = 0;
        long recompBytes = 0;
        if (Directory.Exists(recompSrc))
        {
            foreach (FileInfo fi in new DirectoryInfo(recompSrc).EnumerateFiles("*.c*", SearchOption.AllDirectories))
            {
                recompFileCount++;
                recompBytes += fi.Length;
            }
        }
        bool hasRecomp = recompFileCount > 0;
        bool hasPortOverride = portOverrideDir is not null
            && (File.Exists(Path.Combine(portOverrideDir, "CMakeLists.txt"))
                || Directory.Exists(Path.Combine(portOverrideDir, "rt64"))
                || Directory.EnumerateFiles(portOverrideDir, "*", SearchOption.AllDirectories).Any());
        bool hasPort = hasPortOverride
            || File.Exists(Path.Combine(gameDir, "CMakeLists.txt"))
            || Directory.Exists(Path.Combine(gameDir, "rt64"))
            || Directory.Exists(Path.Combine(recompDir, "rt64"));

        string summaryPath = progressOverride ?? Path.Combine(decompDir, "docs", "progress", "summary.json");
        string inspectPath = Path.Combine(decompDir, "docs", "rom_inspect.json");

        string gameId = "N64 ROM";
        string compilerGuess = "IDO";
        string cic = "CIC-6102";
        long textBytes = 0;
        int estFuncs = 0;
        if (File.Exists(inspectPath))
        {
            try
            {
                using var idoc = JsonDocument.Parse(File.ReadAllText(inspectPath));
                var ir = idoc.RootElement;
                gameId = GetStr(ir, "game_id", gameId);
                compilerGuess = GetStr(ir, "compiler_guess", compilerGuess);
                cic = GetStr(ir, "cic", cic);
                textBytes = GetLong(ir, "text_kb") * 1024;
                estFuncs = GetInt(ir, "jr_ra_count");
            }
            catch { }
        }

        long matchedCode = 0, completeCode = 0, totalCode = textBytes;
        long matchedFuncs = 0, namedFuncs = 0, totalFuncs = estFuncs, gameTotalFuncs = 0;
        long oracleOverrides = 0, shadowCalls = 0, shadowMismatches = 0;
        long shadowVerifiedFuncs = 0, traceOnlyFuncs = 0;
        long sdkCodeBytes = 0, sdkFuncs = 0;
        int polishPassed = 0, polishTotal = 0;
        long completeUnits = 0, totalUnits = 0;
        int authoredFiles = 0, authoredFuncs = 0, cleanFiles = 0, lintFindings = 0;
        long authoredBytes = 0;
        long recStructs = 0, totStructs = 0, namedFields = 0, totFields = 0, namedGlobals = 0, totGlobals = 0, todoFields = 0;
        int fnPtrCasts = 0, gotos = 0, plainCasts = 0, rawCases = 0, placeholderParams = 0;
        string dataNote = File.Exists(inspectPath) ? "rom_inspect.json" : "N64 folder scan";
        var units = new List<UnitRow>();
        PipelineStep? stage5Step = null;

        if (File.Exists(summaryPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(summaryPath));
                var root = doc.RootElement;
                stage5Step = BuildStage5DecompReadyStep(root, gameDir, title);
                (sdkCodeBytes, sdkFuncs) = ExtractCategoryMeasures(root, "sce", "libultra", "sdk");
                (polishPassed, polishTotal) = ReadPolishGates(root);
                dataNote = $"{Path.GetRelativePath(gameDir, summaryPath)} ({GetStr(root, "generated", "live")})";
                long parsedGameTotalFuncs = ResolveStudioTotalFuncs(root, 0);
                if (parsedGameTotalFuncs > 0)
                {
                    gameTotalFuncs = parsedGameTotalFuncs;
                }
                if (root.TryGetProperty("measures", out var m))
                {
                    matchedCode = GetLong(m, "semantic_verified_code", GetLong(m, "matched_code"));
                    completeCode = GetLong(m, "complete_code");
                    long summaryTotalCode = GetLong(m, "total_code");
                    if (summaryTotalCode > 0) totalCode = summaryTotalCode;
                    matchedFuncs = GetLong(m, "semantic_verified_functions", GetLong(m, "matched_functions"));
                    namedFuncs = GetLong(m, "named_functions");
                    long summaryTotalFuncs = GetLong(m, "total_functions");
                    if (summaryTotalFuncs > 0) totalFuncs = summaryTotalFuncs;
                    oracleOverrides = GetLong(m, "oracle_verified_functions");
                    shadowVerifiedFuncs = GetLong(m, "oracle_shadow_functions");
                    traceOnlyFuncs = GetLong(m, "oracle_trace_only_functions");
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
                }
                if (root.TryGetProperty("readability", out var r))
                {
                    recStructs = GetLong(r, "recovered_structs");
                    totStructs = GetLong(r, "total_structs");
                    namedFields = GetLong(r, "named_fields");
                    totFields = GetLong(r, "total_fields");
                    todoFields = GetLong(r, "todo_fields");
                    namedGlobals = GetLong(r, "named_globals");
                    totGlobals = GetLong(r, "total_globals");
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
        }

        if (hasRecomp)
        {
            units.Add(new UnitRow
            {
                Name = "recomp/oracle",
                Category = "recomp",
                SizeBytes = recompBytes,
                SizeLabel = FormatBytes(recompBytes),
                CodePct = 100.0,
                CodeLabel = $"{recompFileCount:N0} C",
                FuncsLabel = "Oracle",
                NamedLabel = oracleOverrides > 0 ? $"{oracleOverrides:N0}" : "Ready",
                StatusLabel = hasPort ? "N64Recomp + RT64" : "N64Recomp Oracle",
                IsComplete = true
            });
        }

        bool hasInspect = File.Exists(inspectPath);
        stage5Step ??= BuildStage5DecompReadyStep(null, gameDir, title);
        double intakePct = hasRecomp ? 100.0 : (hasInspect ? 50.0 : 0.0);
        double namedPct = HonestPct(namedFuncs, Math.Max(totalFuncs, 1));
        double typesPct = ComputeHonestTypesPct(namedPct, recStructs, totStructs, namedFields, totFields, namedGlobals, totGlobals, todoFields);

        long cleanCBytes = Math.Max(completeCode, authoredBytes);
        long cleanCFuncs = Math.Max(authoredFuncs, matchedFuncs);
        long studioTotalFuncs = gameTotalFuncs > 0 ? gameTotalFuncs : totalFuncs;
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

        double verifiedPct = (studioTotalFuncs > 0 && matchedFuncs < studioTotalFuncs && matchedCode >= totalCode)
            ? HonestPct(matchedFuncs, studioTotalFuncs, decimals: 2)
            : HonestPct(matchedCode, Math.Max(totalCode, 1), decimals: 2);
        double stage4Pct = ComputeStage4OraclePct(verifiedPct, oracleOverrides, shadowCalls, shadowMismatches, isSemantic: true);
        string stage4Subtitle = shadowMismatches > 0
            ? $"{oracleOverrides:N0} bridged · {shadowMismatches} err"
            : (shadowCalls > 0
                ? $"{oracleOverrides:N0} bridged · {shadowCalls:N0} runs"
                : $"{oracleOverrides:N0} bridged · 0 shadow runs");
        string shadowMetricDetail = shadowMismatches > 0
            ? $"{shadowMismatches:N0} mismatches"
            : (shadowCalls > 0 ? "0 mismatches" : "0 runs — run Stage 4 shadow harness (-DVERIFY_SEMANTIC=1)");
        string shadowMetricColor = shadowMismatches > 0 ? "#EF4444" : (shadowCalls > 0 ? "#10B981" : "#F59E0B");
        bool bridgeClean = oracleOverrides > 0 && shadowMismatches == 0;
        double oraclePct = !hasPort
            ? 0.0
            : (bridgeClean ? 100.0 : 50.0);
        string oracleText = hasRecomp ? (hasPort ? "N64Recomp + Native Port" : "N64Recomp Oracle") : "Pending S1";

        string? effectivePortDir = hasPortOverride
            ? portOverrideDir
            : (hasPort ? gameDir : null);
        PortBoilerplateReport portReport = PortBoilerplateAuditor.AuditN64Port(title, effectivePortDir);
        double portPct = hasPort ? HonestPct(portReport.WiredCount, Math.Max(portReport.TotalCount, 1)) : 0.0;

        return new GameCanvasSnapshot
        {
            PlatformId = Id,
            Title = title,
            Subtitle = $"{gameId} · {cic} · {compilerGuess} Origin → Semantic C99",
            TotalCodeBytes = totalCode > 0 ? totalCode : recompBytes,
            Appraisal = new DecompAppraisalMetrics
            {
                IsExamined = File.Exists(summaryPath) || hasInspect,
                GameCodeBytes = totalCode > 0 ? totalCode : recompBytes,
                SdkCodeBytes = sdkCodeBytes,
                LiftedCodeBytes = matchedCode,
                GameFunctions = studioTotalFuncs,
                SdkFunctions = sdkFuncs > 0 ? sdkFuncs : Math.Max(0, totalFuncs - studioTotalFuncs),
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
            StatusBadge = hasPort
                ? $"{verifiedPct:0.00}% SEMANTIC · {portPct:0.0}% PC PORT"
                : $"{verifiedPct:0.00}% SEMANTIC · {oracleOverrides} BRIDGED",
            StatusAccentHex = (verifiedPct >= 100.0 && (!hasPort || portPct >= 100.0))
                ? "#10B981"
                : (hasRecomp || verifiedPct > 0 || portPct > 0 ? "#22C55E" : "#64748B"),
            DataSourceNote = dataNote,
            DropdownPctLabel = hasPort
                ? $"{verifiedPct:0.0}% Semantic · {portPct:0.0}% Port"
                : $"{verifiedPct:0.0}% Semantic",
            DropdownPctHex = StageColor(verifiedPct),
            PrimaryPctLabel = $"{verifiedPct:0.0}% Semantic",
            PrimaryPctHex = StageColor(verifiedPct),
            SecondaryPctLabel = hasPort
                ? $"{portPct:0.0}% Port"
                : (hasRecomp ? $"{recompFileCount:N0} Oracle C" : "Intake S0"),
            SecondaryPctHex = hasPort
                ? StageColor(portPct)
                : (hasRecomp ? "#6EE7B7" : "#FCD34D"),
            PortReport = portReport,
            PlatformStrip =
            [
                new() { Label = "ROM", Value = gameId, AccentHex = "#86EFAC" },
                new() { Label = "ORIGIN", Value = compilerGuess, AccentHex = "#CBD5E1" },
                new() { Label = "ORACLE", Value = oracleText, AccentHex = hasRecomp ? "#6EE7B7" : "#FCD34D" },
                new() { Label = "RECOMP", Value = hasRecomp ? $"{recompFileCount:N0} C" : "Pending", AccentHex = hasRecomp ? "#6EE7B7" : "#94A3B8" },
                new() { Label = "VERIFY", Value = "Semantic C99 + Oracle", AccentHex = "#6EE7B7" },
                new() { Label = "BRIDGE", Value = $"{oracleOverrides} overrides", AccentHex = oracleOverrides > 0 ? "#93C5FD" : "#94A3B8" }
            ],
            PipelineSteps =
            [
                Step("0", "Intake & Oracle", intakePct, $"{intakePct:0}%", hasRecomp ? $"{recompFileCount:N0} oracle C" : (hasInspect ? $"{gameId} · Pending S1" : "Pending S0"),
                    detailKind: "intake",
                    summaryHeadline: hasRecomp ? $"{gameId} ({cic}) · {oracleText} ({recompFileCount:N0} C)" : $"{gameId} ({cic}) · Pending N64Recomp (S1)",
                    summaryNote: hasRecomp
                        ? $"ROM inspected and untouched {recompFileCount:N0}-file N64Recomp oracle is present in recomp/src/."
                        : "ROM intake S0 complete — run N64Recomp + RT64 into recomp/ to establish the Stage 1 truth oracle.",
                    metrics:
                    [
                        Metric("ROM Game ID", gameId, $"{cic} · {compilerGuess} origin", hasInspect ? 100.0 : 0.0, "#86EFAC"),
                        Metric("Decomp Folder", Path.GetFileName(decompDir), $"{totalUnits:N0} units · {FormatBytes(totalCode)}", 100.0, "#CBD5E1"),
                        Metric("Truth Oracle (S1)", hasRecomp ? $"{recompFileCount:N0} C files" : "Pending S1", hasRecomp ? "recomp/src/ ready" : "No recomp/src/ found", hasRecomp ? 100.0 : 0.0, hasRecomp ? "#10B981" : "#F59E0B"),
                        Metric("Verify Toolchain", "Semantic C99 + Oracle", "semantic_bridge_gen.py", 100.0, "#6EE7B7")
                    ]),
                Step("1", "Symbols & SDK", namedPct, $"{namedPct:0.0}%", $"{namedFuncs:N0}/{totalFuncs:N0} named",
                    detailKind: "symbols",
                    summaryHeadline: $"{namedFuncs:N0} / {totalFuncs:N0} functions named ({cic})",
                    summaryNote: "Quarantines libultra / RSP microcodes first, then tracks studio N64 function names in symbol_addrs.txt.",
                    metrics:
                    [
                        Metric("Functions Named", $"{namedPct:0.0}%", $"{namedFuncs:N0} of {totalFuncs:N0} functions", namedPct),
                        Metric("Units Tracked", $"{completeUnits:N0}/{Math.Max(totalUnits, 1):N0}", $"{units.Count(u => u.Category == "sce"):N0} SDK units", null, "#10B981"),
                        Metric("Remaining Unnamed", $"{Math.Max(0, totalFuncs - namedFuncs):N0}", "Auto-named stubs left", null, "#94A3B8")
                    ]),
                Step("2", "Types & Structs", typesPct, $"{typesPct:0.0}%", $"{recStructs:N0} structs · {namedGlobals:N0}/{totGlobals:N0} glb",
                    detailKind: "types",
                    summaryHeadline: $"{recStructs:N0}/{totStructs:N0} structs · {namedFields:N0}/{totFields:N0} fields · {namedGlobals:N0}/{totGlobals:N0} globals",
                    summaryNote: "Measures clean typing across structs & globals discovered so far — this denominator grows as new subsystems are mapped in Stage 1.",
                    metrics:
                    [
                        Metric("Structs Recovered", $"{Pct(recStructs, totStructs):0.0}%", $"{recStructs:N0} of {totStructs:N0} discovered structs", Pct(recStructs, totStructs)),
                        Metric("Struct Fields Named", $"{Pct(Math.Max(0, namedFields - todoFields), totFields):0.0}%",
                            todoFields > 0 ? $"{namedFields:N0} of {totFields:N0} fields ({todoFields:N0} TODO)" : $"{namedFields:N0} of {totFields:N0} fields",
                            Pct(Math.Max(0, namedFields - todoFields), totFields)),
                        Metric("Globals Named", $"{Pct(namedGlobals, totGlobals):0.0}%", $"{namedGlobals:N0} of {totGlobals:N0} discovered globals", Pct(namedGlobals, totGlobals))
                    ]),
                Step("3", "Clean C", c99Pct, $"{c99Pct:0.00}%", $"{authoredFiles:N0} C99 files · {lintFindings} lint",
                    detailKind: "clean_c",
                    summaryHeadline: $"{authoredFiles:N0} authored C99 files ({cleanFiles:N0} clean) · {lintFindings:N0} lint findings",
                    summaryNote: "Pure Studio C99 units compiled under host Clang -std=gnu99 and checked with the 15-rule readability gate.",
                    metrics:
                    [
                        Metric("Authored C99 Files", $"{authoredFiles:N0}", $"{cleanFiles:N0} clean · {completeUnits:N0}/{Math.Max(totalUnits, 1):N0} units", c99Pct),
                        Metric("Clean Code Coverage", $"{verifiedPct:0.00}%", $"{FormatBytes(matchedCode)} / {FormatBytes(totalCode)}", verifiedPct),
                        Metric("Readability Lint", $"{lintFindings:N0}", lintFindings == 0 ? "0 findings" : $"{lintFindings:N0} findings", null, lintFindings == 0 ? "#10B981" : "#F59E0B")
                    ]),
                Step("4", "Oracle Verify", stage4Pct, $"{stage4Pct:0.00}%", stage4Subtitle,
                    detailKind: "verify",
                    summaryHeadline: $"{matchedFuncs:N0} / {studioTotalFuncs:N0} lifted · {oracleOverrides:N0} bridged · {shadowCalls:N0} shadow runs · {shadowMismatches:N0} mismatches",
                    summaryNote: "Differential shadow-run verification against N64Recomp truth oracle.",
                    metrics:
                    [
                        Metric("Verified Code", $"{verifiedPct:0.00}%", $"{FormatBytes(matchedCode)} / {FormatBytes(totalCode)}", verifiedPct),
                        Metric("Oracle-Bridged Fns", $"{oracleOverrides:N0}", $"{matchedFuncs:N0} lifted functions", null, "#38BDF8"),
                        Metric("Shadow Checks / Err", $"{shadowCalls:N0}", shadowMetricDetail, null, shadowMetricColor)
                    ]),
                stage5Step
            ],
            HeroCards =
            [
                new()
                {
                    Title = "Symbols & Quarantine",
                    Value = $"{namedPct:0.0}%",
                    Subtitle = $"{namedFuncs:N0} / {totalFuncs:N0} functions named",
                    SecondarySubtitle = $"{completeUnits:N0}/{Math.Max(totalUnits, 1):N0} units · {cic}",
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
                    Title = "Oracle & Port Ready",
                    Value = $"{oraclePct:0.0}%",
                    Subtitle = hasRecomp ? $"{recompFileCount:N0} oracle C · {oracleOverrides} bridged" : "Run N64Recomp + RT64 (S1)",
                    SecondarySubtitle = shadowCalls > 0
                        ? (hasPort ? $"{portReport.WiredCount}/{portReport.TotalCount} hooks · {shadowCalls:N0} shadow calls" : $"{shadowCalls:N0} shadow calls ({shadowMismatches} mismatches)")
                        : (hasPort ? $"{portReport.WiredCount}/{portReport.TotalCount} hooks wired" : (hasRecomp ? "Ready for native port + semantic bridge" : "No recomp/src/ found")),
                    Percent = oraclePct,
                    AccentHex = StageColor(oraclePct)
                }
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
                new() { Label = "Raw switch cases", Count = rawCases },
                new() { Label = "Placeholder params", Count = placeholderParams },
                .. (todoFields > 0 ? new[] { new DebtPill { Label = "TODO struct fields", Count = (int)todoFields } } : Array.Empty<DebtPill>())
            ],
            Units = units
        };
    }

    private static long GetLong(JsonElement el, string prop, long fallback = 0)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.TryGetInt64(out long n) ? n : fallback;

    private static int GetInt(JsonElement el, string prop, int fallback = 0)
        => (int)GetLong(el, prop, fallback);

    private static string GetStr(JsonElement el, string prop, string fallback = "")
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? fallback)
            : fallback;
}
