using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using DecompObserver.Models;
using DecompObserver.Services;
using DecompObserver.Views;

namespace DecompObserver.Platforms;

public sealed class Ps2PlatformProvider : ConsoleBoilerplateProvider
{
    private static readonly Regex AutoSymRegex = new(@"^(func|sub|D|jtbl)_[0-9A-Fa-f]{8}$", RegexOptions.Compiled);
    private static readonly Regex ElfIdRegex = new(@"\b(SL[UPEM][SM][-_]\d{3}\.\d{2})\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SdkRegex = new(@"SDK\s*\*{0,2}([0-9]+\.[0-9]+(?:\.[0-9]+)?(?:\s*[–-]\s*[0-9]+\.[0-9]+(?:\.[0-9]+)?)?)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public override string Id => PlatformIds.Ps2;
    public override string DisplayName => "PS2";
    public override string ShortBadge => "PS2 · R5900 EE";
    public override string AccentHex => "#3B82F6";

    public override Control CreatePlatformView(Action<string, GameCanvasSnapshot> onAction)
        => new Ps2PlatformView(onAction);

    public override void BindSnapshot(Control view, GameCanvasSnapshot snapshot)
    {
        if (view is Ps2PlatformView ps2View)
        {
            ps2View.Bind(snapshot);
        }
        else
        {
            base.BindSnapshot(view, snapshot);
        }
    }

    public override IReadOnlyList<GameCanvasSnapshot> ScanGames(string hubRoot)
    {
        var results = new List<GameCanvasSnapshot>();
        string gamesDir = Path.Combine(hubRoot, "PlayStation 2", "games");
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
        string? decompDir = ResolveOverrideDir(gameDir, slotOverrides?.Decomp) ?? FindDecompRepo(gameDir);
        string? portDir = ResolveOverrideDir(gameDir, slotOverrides?.Port) ?? FindPortRepo(gameDir);
        string? recompDir = ResolveOverrideDir(gameDir, slotOverrides?.Recomp) ?? (Directory.Exists(Path.Combine(gameDir, "recomp")) ? Path.Combine(gameDir, "recomp") : null);
        string? progressOverride = ResolveOverrideFile(gameDir, slotOverrides?.Progress);

        GameCanvasSnapshot snap = ScanSingleGame(title, gameDir, decompDir, portDir, progressOverride);
        snap.GameDir = gameDir;
        snap.DecompDir = decompDir;
        snap.RecompDir = recompDir;
        return snap;
    }

    private GameCanvasSnapshot ScanSingleGame(
        string title,
        string gameDir,
        string? decompDir,
        string? portDir,
        string? progressOverride = null)
    {
        string elfName = DetectElfId(decompDir, gameDir);
        string sdkLabel = DetectSdk(decompDir);
        PortBoilerplateReport portReport = PortBoilerplateAuditor.AuditPs2Port(title, portDir);
        string portLabel = portReport.PortName;

        string? summaryPath = progressOverride is not null && !progressOverride.EndsWith("pal\\progress.json", StringComparison.OrdinalIgnoreCase) && !progressOverride.EndsWith("pal/progress.json", StringComparison.OrdinalIgnoreCase)
            ? progressOverride
            : (decompDir is not null ? Path.Combine(decompDir, "docs", "progress", "summary.json") : null);
        if (summaryPath is not null && File.Exists(summaryPath))
        {
            GameCanvasSnapshot? fromSummary = TryBuildFromSummary(title, gameDir, decompDir ?? gameDir, summaryPath, elfName, sdkLabel, portLabel, portReport);
            if (fromSummary is not null)
            {
                return fromSummary;
            }
        }

        string? icoProgressPath = progressOverride is not null && (progressOverride.EndsWith("pal\\progress.json", StringComparison.OrdinalIgnoreCase) || progressOverride.EndsWith("pal/progress.json", StringComparison.OrdinalIgnoreCase))
            ? progressOverride
            : (decompDir is not null ? Path.Combine(decompDir, "docs", "pal", "progress.json") : null);
        if (icoProgressPath is not null && File.Exists(icoProgressPath))
        {
            GameCanvasSnapshot? fromIco = TryBuildFromIcoProgress(title, gameDir, decompDir ?? gameDir, icoProgressPath, elfName, sdkLabel, portLabel, portReport);
            if (fromIco is not null)
            {
                return fromIco;
            }
        }

        return BuildFromScaffold(title, gameDir, decompDir, elfName, sdkLabel, portLabel, portReport);
    }

    private GameCanvasSnapshot? TryBuildFromSummary(
        string title,
        string gameDir,
        string decompDir,
        string summaryPath,
        string elfName,
        string sdkLabel,
        string portLabel,
        PortBoilerplateReport portReport)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(summaryPath));
            var root = doc.RootElement;
            if (!root.TryGetProperty("measures", out var m))
            {
                return null;
            }

            long matchedCode = GetLong(m, "matched_code");
            long completeCode = GetLong(m, "complete_code");
            long totalCode = GetLong(m, "total_code");
            long matchedFuncs = GetLong(m, "matched_functions");
            long namedFuncs = GetLong(m, "named_functions");
            long totalFuncs = GetLong(m, "total_functions");
            long completeUnits = GetLong(m, "complete_units");
            long totalUnits = GetLong(m, "total_units");
            long oracleOverrides = GetLong(m, "oracle_verified_functions");
            long shadowCalls = GetLong(m, "oracle_shadow_calls");
            long shadowMismatches = GetLong(m, "oracle_shadow_mismatches");
            long semanticVerifiedCode = GetLong(m, "semantic_verified_code");
            long semanticVerifiedFuncs = GetLong(m, "semantic_verified_functions");

            var (gameCFiles, gameCLines, sceCFiles, headerFiles) = CountSourceTree(decompDir);
            int authoredFiles = gameCFiles + sceCFiles;
            int authoredFuncs = 0;
            long authoredBytes = 0;
            int cleanFiles = gameCFiles;
            int lintFindings = 0;

            if (root.TryGetProperty("authored_c", out var ac))
            {
                authoredFiles = GetInt(ac, "files", authoredFiles);
                gameCLines = GetInt(ac, "lines", gameCLines);
                authoredFuncs = GetInt(ac, "functions");
                authoredBytes = GetLong(ac, "code_bytes");
                cleanFiles = GetInt(ac, "clean_files", authoredFiles);
                lintFindings = GetInt(ac, "lint_findings");
            }

            string explicitVerify = GetStr(root, "verify");
            string explicitMode = GetStr(root, "mode");
            bool isSemantic = string.Equals(explicitMode, "semantic", StringComparison.OrdinalIgnoreCase)
                || File.Exists(Path.Combine(decompDir, "config", "decomp_mode.json"))
                || File.Exists(Path.Combine(decompDir, "config", "semantic_overrides.json"));
            string recompSrcDir = Path.Combine(gameDir, "recomp", "src");
            int recompCppCount = 0;
            long recompBytes = 0;
            if (Directory.Exists(recompSrcDir))
            {
                foreach (FileInfo fi in new DirectoryInfo(recompSrcDir).EnumerateFiles("*.cpp", SearchOption.AllDirectories))
                {
                    recompCppCount++;
                    recompBytes += fi.Length;
                }
            }
            bool hasRecomp = recompCppCount > 0;

            string recompDiscDir = Path.Combine(gameDir, "recomp", "disc");
            int irxCount = Directory.Exists(recompDiscDir)
                ? new DirectoryInfo(recompDiscDir).EnumerateFiles("*.*", SearchOption.AllDirectories)
                    .Count(fi => fi.Extension.Equals(".irx", StringComparison.OrdinalIgnoreCase)
                              || fi.Extension.Equals(".img", StringComparison.OrdinalIgnoreCase))
                : 0;
            bool hasAutoBindings = File.Exists(Path.Combine(decompDir, "src", "sdk_auto_bindings.cpp"));
            bool hasAtlas = File.Exists(Path.Combine(decompDir, "docs", "RDRAM_PASSTHROUGH_ATLAS.json"));
            bool hasBridge = File.Exists(Path.Combine(decompDir, "bridge", "semantic_bridge.c"));

            long effectiveCode = isSemantic && semanticVerifiedCode > 0 ? semanticVerifiedCode : matchedCode;
            long effectiveFuncs = isSemantic && semanticVerifiedFuncs > 0 ? semanticVerifiedFuncs : matchedFuncs;

            double codePct = HonestPct(matchedCode, totalCode, decimals: 2);
            double namedPct = HonestPct(namedFuncs, totalFuncs);

            string toolchain = !string.IsNullOrEmpty(explicitVerify)
                ? explicitVerify
                : (isSemantic ? "Semantic C99 + Oracle" : (matchedCode > 0 ? "Ref Matching" : "Semantic C99 (Clang)"));
            int remainingHooks = Math.Max(0, portReport.TotalCount - portReport.WiredCount);
            int sdkSymCount = CountQuarantinedSdkSymbols(decompDir);

            long recStructs = 0, totStructs = 0, namedFields = 0, totFields = 0, namedGlobals = 0, totGlobals = 0, todoFields = 0;
            var readRows = new List<ReadabilityRow>();
            var debtPills = new List<DebtPill>();
            if (root.TryGetProperty("readability", out var r))
            {
                recStructs = GetLong(r, "recovered_structs");
                totStructs = GetLong(r, "total_structs");
                namedFields = GetLong(r, "named_fields");
                totFields = GetLong(r, "total_fields");
                todoFields = GetLong(r, "todo_fields");
                namedGlobals = GetLong(r, "named_globals");
                totGlobals = GetLong(r, "total_globals");

                AddCov(readRows, "Structs recovered", recStructs, totStructs);
                AddCov(readRows, "Struct fields named", namedFields, totFields);
                AddCov(readRows, "Field uses named", GetLong(r, "named_field_uses"), GetLong(r, "field_uses"));
                AddCov(readRows, "Globals named", namedGlobals, totGlobals);
                AddCov(readRows, "Bit operations named", GetLong(r, "named_bit_ops"), GetLong(r, "bit_ops"));

                if (lintFindings > 0 || authoredFiles > 0 || isSemantic)
                {
                    debtPills.Add(new DebtPill { Label = "Lint findings", Count = lintFindings });
                }
                if (isSemantic)
                {
                    debtPills.Add(new DebtPill { Label = "Oracle mismatches", Count = (int)shadowMismatches });
                }
                debtPills.Add(new DebtPill { Label = "Fn-ptr casts", Count = GetInt(r, "fn_ptr_casts") });
                int matchComments = GetInt(r, "match_comments");
                if (!isSemantic || matchComments > 0)
                {
                    debtPills.Add(new DebtPill { Label = "// match: notes", Count = matchComments });
                }
                debtPills.Add(new DebtPill { Label = "Gotos", Count = GetInt(r, "gotos") });
                debtPills.Add(new DebtPill { Label = "Plain casts", Count = GetInt(r, "plain_pointer_casts") });
                debtPills.Add(new DebtPill { Label = "Raw switch cases", Count = GetInt(r, "raw_case_labels") });
                debtPills.Add(new DebtPill { Label = "Placeholder params", Count = GetInt(r, "placeholder_params") });
                debtPills.Add(new DebtPill { Label = "Local externs", Count = GetInt(r, "local_declarations") });
                if (todoFields > 0)
                {
                    debtPills.Add(new DebtPill { Label = "TODO struct fields", Count = (int)todoFields });
                }
            }

            long cleanCBytes = Math.Max(completeCode, authoredBytes);
            long totalData = GetLong(m, "total_data");
            long studioTotalFuncs = ResolveStudioTotalFuncs(root, totalFuncs);
            long cleanCFuncs = Math.Max(authoredFuncs, effectiveFuncs);
            bool codeDenomIncomplete = studioTotalFuncs > 0
                && cleanCFuncs < studioTotalFuncs
                && (effectiveCode >= totalCode
                    || (authoredBytes > 0 && authoredBytes >= totalCode)
                    || totalCode < studioTotalFuncs * 16L);
            double cleanCPct = codeDenomIncomplete
                ? HonestPct(cleanCFuncs, studioTotalFuncs, decimals: 2)
                : HonestPct(cleanCBytes, totalCode, decimals: 2);
            if (authoredFiles > 0 && cleanFiles < authoredFiles)
            {
                cleanCPct = Math.Round(cleanCPct * ((double)cleanFiles / authoredFiles), 2);
            }
            if (lintFindings > 0 || (studioTotalFuncs > 0 && cleanCFuncs < studioTotalFuncs))
            {
                cleanCPct = Math.Min(cleanCPct, 99.99);
            }
            double verifiedPct = codeDenomIncomplete
                ? HonestPct(effectiveFuncs, studioTotalFuncs, decimals: 2)
                : (isSemantic && totalCode > 0 && semanticVerifiedCode > 0
                    ? HonestPct(effectiveCode, totalCode, decimals: 2)
                    : codePct);
            long displayTotalSizeBytes = totalCode;
            if (codeDenomIncomplete)
            {
                long elfFileBytes = 0;
                string elfJson = Path.Combine(decompDir, "docs", "elf_summary.json");
                if (File.Exists(elfJson))
                {
                    try
                    {
                        using var edoc = JsonDocument.Parse(File.ReadAllText(elfJson));
                        elfFileBytes = GetLong(edoc.RootElement, "size_bytes");
                    }
                    catch { }
                }
                displayTotalSizeBytes = Math.Max(displayTotalSizeBytes, Math.Max(elfFileBytes, totalData));
            }
            double portPct = portReport.PortName == "None"
                ? 0.0
                : HonestPct(portReport.WiredCount, portReport.TotalCount);

            string badge = isSemantic
                ? $"{verifiedPct:0.00}% SEMANTIC · {portPct:0.0}% PC PORT"
                : $"{verifiedPct:0.00}% REF MATCH · {portPct:0.0}% PC PORT";
            string badgeHex = (verifiedPct >= 100.0 && portPct >= 100.0) ? "#10B981" : (verifiedPct > 0 || portPct > 0 ? "#38BDF8" : "#64748B");

            string gameBreakdown = "";
            string sceBreakdown = "";
            if (root.TryGetProperty("categories", out var catArr) && catArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in catArr.EnumerateArray())
                {
                    string cid = GetStr(c, "id");
                    var cm = c.TryGetProperty("measures", out var cmEl) ? cmEl : m;
                    long cmc = GetLong(cm, "matched_code");
                    long ctc = GetLong(cm, "total_code");
                    long cmf = GetLong(cm, "matched_functions");
                    long ctf = GetLong(cm, "total_functions");
                    double cp = HonestPct(cmc, ctc, decimals: 2);
                    if (cid == "game") gameBreakdown = $"Game {cp:0.00}%";
                    else if (cid == "sce") sceBreakdown = ctc > 0 ? $"SDK {cp:0.00}%" : (ctf > 0 ? $"{cmf:N0} SDK quarantined" : $"{sdkSymCount:N0} SDK syms");
                }
            }
            string splitDetail = string.Join(" · ", new[] { gameBreakdown, sceBreakdown }.Where(s => !string.IsNullOrEmpty(s)));
            if (isSemantic)
            {
                splitDetail = string.IsNullOrEmpty(splitDetail)
                    ? $"{effectiveFuncs:N0} / {studioTotalFuncs:N0} fns lifted · {oracleOverrides} oracle-bridged"
                    : $"{splitDetail} · {oracleOverrides} oracle-bridged";
            }
            string decompSecondary = $"{effectiveCode:N0} / {totalCode:N0} B · {effectiveFuncs:N0} fns · {completeUnits:N0}/{totalUnits:N0} units";
            if (shadowCalls > 0)
            {
                decompSecondary += $" · {shadowCalls:N0} shadow checks";
            }
            else if (Math.Abs(cleanCPct - verifiedPct) >= 1.0)
            {
                decompSecondary += $" · {cleanCPct:0.0}% C authored";
            }

            string cardTitle = isSemantic ? "Semantic Decomp" : "Decomp Progress (Ref)";
            string unitWord = isSemantic ? "Semantic" : "Decomp";
            bool hasBoot = !string.Equals(elfName, "PS2 ELF", StringComparison.OrdinalIgnoreCase) || totalFuncs > 0;
            double intakePct = !isSemantic ? 100.0 : (hasRecomp ? 100.0 : (hasBoot ? 50.0 : 0.0));
            double typesPct = ComputeHonestTypesPct(namedPct, recStructs, totStructs, namedFields, totFields, namedGlobals, totGlobals, todoFields);
            double stage4Pct = ComputeStage4OraclePct(verifiedPct, oracleOverrides, shadowCalls, shadowMismatches, isSemantic);
            string stage4Subtitle = !isSemantic
                ? $"{effectiveFuncs:N0}/{totalFuncs:N0} fns matched"
                : (shadowMismatches > 0
                    ? $"{oracleOverrides:N0} bridged · {shadowMismatches} err"
                    : (shadowCalls > 0
                        ? $"{oracleOverrides:N0} bridged · {shadowCalls:N0} runs"
                        : $"{oracleOverrides:N0} bridged · 0 shadow runs"));
            string shadowMetricDetail = shadowMismatches > 0
                ? $"{shadowMismatches:N0} mismatches"
                : (shadowCalls > 0
                    ? "0 mismatches"
                    : (isSemantic ? "0 runs — run Stage 4 shadow harness (-DVERIFY_SEMANTIC=1)" : "N/A"));
            string shadowMetricColor = shadowMismatches > 0
                ? "#EF4444"
                : (shadowCalls > 0 || !isSemantic ? "#10B981" : "#F59E0B");

            var pipelineSteps = new List<PipelineStep>
            {
                Step("0", "Intake & Oracle", intakePct, $"{intakePct:0}%",
                    !isSemantic ? $"{elfName} · Ref Toolchain" : (hasRecomp ? $"{recompCppCount:N0} C++ · {irxCount} IOP" : $"{elfName} · Pending S1"),
                    detailKind: "intake",
                    summaryHeadline: !isSemantic ? $"{elfName} · Reference Archive" : (hasRecomp ? $"{elfName} · PS2Recomp ({recompCppCount:N0} C++)" : $"{elfName} · Pending PS2Recomp (Stage 1)"),
                    summaryNote: !isSemantic
                        ? "Historical reference repository using vintage compiler toolchain."
                        : (hasRecomp ? $"Retail ISO/ELF unpacked: {recompCppCount:N0} PS2Recomp C++ files and {irxCount} IOP .irx/.img modules ready." : "Bootstrap complete — run PS2Recomp + paraLLEl-GS into recomp/ to unlock shadow verification."),
                    metrics:
                    [
                        Metric("Retail Boot ELF", elfName, "Extracted from retail disc image", 100.0, "#93C5FD"),
                        Metric("PS2Recomp C++ (S1)", hasRecomp ? $"{recompCppCount:N0} files" : (isSemantic ? "Pending S1" : "Ref Matching"),
                            hasRecomp ? $"Untouched recomp/src/ oracle ({irxCount} IOP modules)" : "No recomp/src/*.cpp oracle found",
                            hasRecomp ? 100.0 : (isSemantic ? 0.0 : 100.0), hasRecomp ? "#10B981" : "#F59E0B"),
                        Metric("SDK / RDRAM / Bridge",
                            $"{(hasAutoBindings ? "Auto" : "—")}/{(hasAtlas ? "Atlas" : "—")}/{(hasBridge ? "Bridge" : "—")}",
                            "sdk_auto_bindings.cpp · RDRAM atlas · semantic_bridge.c",
                            (hasAutoBindings ? 34.0 : 0.0) + (hasAtlas ? 33.0 : 0.0) + (hasBridge ? 33.0 : 0.0), "#6EE7B7"),
                        Metric("Verify Toolchain", toolchain, "Active verification target", 100.0, "#6EE7B7")
                    ]),
                Step("1", "Symbols & SDK", namedPct, $"{namedPct:0.0}%",
                    $"{namedFuncs:N0}/{totalFuncs:N0} · {sdkSymCount:N0} SDK",
                    detailKind: "symbols",
                    summaryHeadline: $"{namedFuncs:N0} / {totalFuncs:N0} functions named ({sdkSymCount:N0} SDK quarantined)",
                    summaryNote: "Tags Sony PS2 SDK / CRT functions first, then names studio gameplay functions in config/symbol_addrs.txt.",
                    metrics:
                    [
                        Metric("Functions Named", $"{namedPct:0.0}%", $"{namedFuncs:N0} of {totalFuncs:N0} total functions", namedPct),
                        Metric("SDK Quarantined", $"{sdkSymCount:N0}", "Sony lib*/CRT isolated", null, "#10B981"),
                        Metric("Remaining Unnamed", $"{Math.Max(0, totalFuncs - namedFuncs):N0}", "Auto-named func_* stubs left", null, Math.Max(0, totalFuncs - namedFuncs) == 0 ? "#10B981" : "#94A3B8")
                    ]),
                Step("2", "Types & Structs", typesPct, $"{typesPct:0.0}%",
                    totGlobals > 0 ? $"{recStructs:N0} structs · {namedGlobals:N0}/{totGlobals:N0} glb" : $"{recStructs:N0}/{totStructs:N0} structs · {namedFields:N0} flds",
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
                Step("3", "Clean C", cleanCPct, $"{cleanCPct:0.00}%",
                    isSemantic ? $"{authoredFiles:N0} C99 · {lintFindings} lint" : $"{completeUnits:N0}/{totalUnits:N0} units · {authoredFiles:N0} C",
                    detailKind: "clean_c",
                    summaryHeadline: $"{authoredFiles:N0} C files ({gameCLines:N0} lines) · {cleanFiles:N0} lint-clean",
                    summaryNote: "Pure Studio C99 units under src/game/ checked against the 15-rule readability gate and host Clang -std=gnu99.",
                    metrics:
                    [
                        Metric("Authored C Files", $"{authoredFiles:N0}", $"{cleanFiles:N0} clean · {gameCLines:N0} lines", authoredFiles > 0 ? HonestPct(cleanFiles, authoredFiles) : 0.0),
                        Metric("Clean Code Coverage", $"{cleanCPct:0.00}%", $"{FormatBytes(cleanCBytes)} of {FormatBytes(totalCode)}", cleanCPct),
                        Metric("Readability Lint", $"{lintFindings:N0}", lintFindings == 0 ? "0 readability findings" : $"{lintFindings:N0} findings to resolve", null, lintFindings == 0 ? "#10B981" : "#F59E0B")
                    ]),
                Step("4", isSemantic ? "Oracle Verify" : "Ref Match", stage4Pct, $"{stage4Pct:0.00}%",
                    stage4Subtitle,
                    detailKind: "verify",
                    summaryHeadline: isSemantic
                        ? $"{effectiveFuncs:N0} / {studioTotalFuncs:N0} lifted · {oracleOverrides:N0} oracle-bridged · {shadowCalls:N0} shadow runs · {shadowMismatches:N0} mismatches"
                        : $"{effectiveFuncs:N0} / {totalFuncs:N0} functions matched ({FormatBytes(effectiveCode)} / {FormatBytes(totalCode)})",
                    summaryNote: isSemantic
                        ? "Differential shadow-run verification comparing lifted Studio C99 against the untouched PS2Recomp oracle (-DVERIFY_SEMANTIC=1)."
                        : "Byte-for-byte reference verification against original PS2 ELF.",
                    metrics:
                    [
                        Metric("Verified Code", $"{verifiedPct:0.00}%", $"{FormatBytes(effectiveCode)} / {FormatBytes(totalCode)}", verifiedPct),
                        Metric(isSemantic ? "Oracle-Bridged Fns" : "Matched Functions", $"{(isSemantic ? oracleOverrides : effectiveFuncs):N0}",
                            isSemantic ? $"{effectiveFuncs:N0} lifted in {completeUnits:N0}/{totalUnits:N0} units" : $"of {totalFuncs:N0} total functions", null, "#38BDF8"),
                        Metric("Shadow Checks / Err", $"{shadowCalls:N0}", shadowMetricDetail, null, shadowMetricColor)
                    ]),
                BuildStage5DecompReadyStep(root, gameDir, title, isRefArchive: !isSemantic)
            };

            var cards = new List<MetricCard>
            {
                new()
                {
                    Title = "Symbols & Quarantine",
                    Value = $"{namedPct:0.0}%",
                    Subtitle = $"{namedFuncs:N0} / {totalFuncs:N0} functions named",
                    SecondarySubtitle = $"{sdkSymCount:N0} SDK symbols quarantined",
                    Percent = namedPct,
                    AccentHex = StageColor(namedPct)
                },
                new()
                {
                    Title = cardTitle,
                    Value = $"{verifiedPct:0.00}%",
                    Subtitle = !string.IsNullOrEmpty(splitDetail) ? splitDetail : $"{effectiveFuncs:N0} / {totalFuncs:N0} functions verified",
                    SecondarySubtitle = decompSecondary,
                    Percent = verifiedPct,
                    AccentHex = StageColor(verifiedPct)
                },
                new()
                {
                    Title = "PC Port Ready",
                    Value = $"{portPct:0.0}%",
                    Subtitle = portReport.PortName == "None"
                        ? "No PC port repository"
                        : $"{portReport.WiredCount} / {portReport.TotalCount} hooks wired · {remainingHooks} remaining",
                    SecondarySubtitle = portReport.PortName == "None"
                        ? (hasRecomp ? $"Oracle ready: {recompCppCount:N0} C++ · {oracleOverrides} bridged" : "Not initialized")
                        : portReport.PortName,
                    Percent = portPct,
                    AccentHex = StageColor(portPct)
                }
            };

            var cats = new List<CategoryBar>();

            var units = new List<UnitRow>();
            if (root.TryGetProperty("units", out var uArr) && uArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var u in uArr.EnumerateArray())
                {
                    long codeTot = GetLong(u, "code_total");
                    long codeMatch = GetLong(u, "code_matched");
                    long dataTot = GetLong(u, "data_total");
                    long fTot = GetLong(u, "functions_total");
                    long fMatch = GetLong(u, "functions_matched");
                    long fNamed = GetLong(u, "functions_named");
                    long fAuth = GetLong(u, "authored_functions");
                    bool comp = u.TryGetProperty("complete", out var cmp) && cmp.ValueKind == JsonValueKind.True;
                    string explicitStatus = GetStr(u, "status");
                    string uName = GetStr(u, "name");
                    string uCat = GetStr(u, "category", "game");

                    long displaySize = codeTot > 0 ? codeTot : dataTot;
                    double rowPct = codeTot > 0 ? Pct(codeMatch, codeTot) : (comp ? 100.0 : 0.0);
                    double funcPct = fTot > 0 ? Pct(fMatch, fTot) : (comp ? 100.0 : 0.0);
                    double fNamedPct = fTot > 0 ? Pct(fNamed, fTot) : (comp ? 100.0 : 0.0);
                    string codeLbl = $"{rowPct:0.0}%";
                    string funcLbl = fAuth > 0 && fMatch == 0
                        ? $"{Pct(fAuth, Math.Max(fTot, 1)):0.0}% (C)"
                        : $"{funcPct:0.0}%";
                    string statusLbl = !string.IsNullOrEmpty(explicitStatus)
                        ? explicitStatus
                        : comp
                            ? (isSemantic ? "Semantic C99" : "Linked")
                            : codeMatch > 0 ? "Partial" : "ASM";

                    units.Add(new UnitRow
                    {
                        Name = uName,
                        Category = uCat,
                        SizeBytes = displaySize,
                        SizeLabel = FormatBytes(displaySize),
                        CodePct = rowPct,
                        CodeLabel = codeLbl,
                        FuncsLabel = funcLbl,
                        NamedLabel = $"{fNamedPct:0.0}%",
                        StatusLabel = statusLbl,
                        IsComplete = comp
                    });
                }
            }

            string dropPct = portReport.PortName == "None"
                ? $"{verifiedPct:0.0}% {unitWord}"
                : $"{verifiedPct:0.0}% {unitWord} · {portPct:0.0}% Port";
            string dropHex = StageColor(verifiedPct);

            if (hasRecomp)
            {
                units.Add(new UnitRow
                {
                    Name = "recomp/oracle",
                    Category = "recomp",
                    SizeBytes = recompBytes,
                    SizeLabel = FormatBytes(recompBytes),
                    CodePct = 100.0,
                    CodeLabel = $"{recompCppCount:N0} C++",
                    FuncsLabel = $"{irxCount} IOP",
                    NamedLabel = oracleOverrides > 0 ? $"{oracleOverrides:N0}" : "Ready",
                    StatusLabel = hasBridge ? "PS2Recomp + Bridge" : "PS2Recomp Oracle",
                    IsComplete = true
                });
            }

            string repoName = Path.GetFileName(decompDir);
            (long sceCatCode, long sceCatFuncs) = ExtractCategoryMeasures(root, "sce", "sdk");
            (int polishPassed, int polishTotal) = ReadPolishGates(root);
            long shadowVerifiedFuncs = GetLong(m, "oracle_shadow_functions");
            long traceOnlyFuncs = GetLong(m, "oracle_trace_only_functions");
            long resolvedGameBytes = displayTotalSizeBytes > 0 ? displayTotalSizeBytes : units.Where(u => u.Category != "recomp").Sum(u => u.SizeBytes);

            return new GameCanvasSnapshot
            {
                PlatformId = Id,
                Title = title,
                Subtitle = $"{repoName} · {elfName} · {sdkLabel}",
                TotalCodeBytes = resolvedGameBytes,
                Appraisal = new DecompAppraisalMetrics
                {
                    IsExamined = true,
                    GameCodeBytes = resolvedGameBytes,
                    SdkCodeBytes = sceCatCode,
                    LiftedCodeBytes = effectiveCode,
                    GameFunctions = studioTotalFuncs,
                    SdkFunctions = sceCatFuncs > 0 ? sceCatFuncs : sdkSymCount,
                    NamedFunctions = namedFuncs,
                    LiftedFunctions = effectiveFuncs,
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
                    PolishGatesTotal = polishTotal,
                    MiddlewareTags = ParseMiddlewareTagsFromElfSummary(decompDir)
                },
                StatusBadge = badge,
                StatusAccentHex = badgeHex,
                DataSourceNote = $"{Path.GetRelativePath(gameDir, summaryPath)} ({GetStr(root, "generated", "live")})",
                ActionTag = "open_port_options",
                ActionLabel = "PC Port Options",
                DropdownPctLabel = dropPct,
                DropdownPctHex = dropHex,
                PrimaryPctLabel = $"{verifiedPct:0.0}% {unitWord}",
                PrimaryPctHex = StageColor(verifiedPct),
                SecondaryPctLabel = portReport.PortName == "None" ? "" : $"{portPct:0.0}% Port",
                SecondaryPctHex = StageColor(portPct),
                PortReport = portReport,
                PlatformStrip =
                [
                    new() { Label = "REPO", Value = repoName, AccentHex = "#CBD5E1" },
                    new() { Label = "ELF", Value = elfName, AccentHex = "#93C5FD" },
                    new() { Label = "ORACLE", Value = hasRecomp ? "PS2Recomp" : "None", AccentHex = hasRecomp ? "#6EE7B7" : "#94A3B8" },
                    new() { Label = "RECOMP", Value = hasRecomp ? $"{recompCppCount:N0} C++" : "None", AccentHex = hasRecomp ? "#6EE7B7" : "#94A3B8" },
                    new() { Label = "BRIDGE", Value = $"{oracleOverrides:N0} br", AccentHex = oracleOverrides > 0 ? "#93C5FD" : "#94A3B8" },
                    new() { Label = "VERIFY", Value = toolchain, AccentHex = (isSemantic || matchedCode > 0) ? "#6EE7B7" : "#FCD34D" },
                    new() { Label = "PORT", Value = portLabel, AccentHex = portLabel == "None" ? "#64748B" : "#6EE7B7" }
                ],
                PipelineSteps = pipelineSteps,
                HeroCards = cards,
                Categories = cats,
                ReadabilityRows = readRows,
                DebtPills = debtPills,
                Units = units
            };
        }
        catch
        {
            return null;
        }
    }

    private GameCanvasSnapshot? TryBuildFromIcoProgress(
        string title,
        string gameDir,
        string decompDir,
        string progressPath,
        string elfName,
        string sdkLabel,
        string portLabel,
        PortBoilerplateReport portReport)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(progressPath));
            var root = doc.RootElement;
            if (!root.TryGetProperty("totals", out var t))
            {
                return null;
            }
            long matchedFuncs = GetLong(t, "matched_funcs");
            long totalFuncs = GetLong(t, "total_funcs");
            long matchedBytes = GetLong(t, "matched_bytes");
            long totalBytes = GetLong(t, "total_bytes");
            double pct = HonestPct(matchedBytes, Math.Max(totalBytes, 1), decimals: 2);
            double fnPct = HonestPct(matchedFuncs, Math.Max(totalFuncs, 1));
            var units = new List<UnitRow>();
            if (root.TryGetProperty("programmers", out var progs) && progs.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in progs.EnumerateArray())
                {
                    if (!p.TryGetProperty("tus", out var tus) || tus.ValueKind != JsonValueKind.Array) continue;
                    foreach (var u in tus.EnumerateArray())
                    {
                        long mb = GetLong(u, "matched_bytes");
                        long tb = GetLong(u, "total_bytes");
                        long mf = GetLong(u, "matched_funcs");
                        long tf = GetLong(u, "total_funcs");
                        double up = tb > 0 ? Pct(mb, tb) : 100.0;
                        double fp = tf > 0 ? Pct(mf, tf) : 100.0;
                        units.Add(new UnitRow
                        {
                            Name = GetStr(u, "path", GetStr(u, "name")),
                            Category = GetStr(p, "name").Contains("sce", StringComparison.OrdinalIgnoreCase) ? "sce" : "game",
                            SizeBytes = tb,
                            SizeLabel = FormatBytes(tb),
                            CodePct = up,
                            CodeLabel = $"{up:0.0}%",
                            FuncsLabel = $"{fp:0.0}%",
                            NamedLabel = $"{fp:0.0}%",
                            StatusLabel = up >= 100.0 ? "Ref Match" : "Partial",
                            IsComplete = up >= 100.0
                        });
                    }
                }
            }

            string repoName = Path.GetFileName(decompDir);
            return new GameCanvasSnapshot
            {
                PlatformId = Id,
                Title = title,
                Subtitle = $"{repoName} · {elfName} · Reference Archive",
                TotalCodeBytes = totalBytes,
                Appraisal = new DecompAppraisalMetrics
                {
                    IsExamined = true,
                    GameCodeBytes = totalBytes,
                    LiftedCodeBytes = matchedBytes,
                    GameFunctions = totalFuncs,
                    NamedFunctions = matchedFuncs,
                    LiftedFunctions = matchedFuncs
                },
                StatusBadge = $"{pct:0.00}% REF ARCHIVE",
                StatusAccentHex = "#10B981",
                DataSourceNote = Path.GetRelativePath(gameDir, progressPath),
                ActionTag = "open_port_options",
                ActionLabel = "PC Port Options",
                DropdownPctLabel = $"{pct:0.0}% Ref",
                DropdownPctHex = StageColor(pct),
                PrimaryPctLabel = $"{pct:0.0}% Ref",
                PrimaryPctHex = StageColor(pct),
                SecondaryPctLabel = "",
                SecondaryPctHex = "#64748B",
                PortReport = portReport,
                PlatformStrip =
                [
                    new() { Label = "REPO", Value = repoName, AccentHex = "#CBD5E1" },
                    new() { Label = "ELF", Value = elfName, AccentHex = "#93C5FD" },
                    new() { Label = "SDK", Value = sdkLabel, AccentHex = "#CBD5E1" },
                    new() { Label = "VERIFY", Value = "Ref Matching (Archived)", AccentHex = "#6EE7B7" },
                    new() { Label = "PORT", Value = portLabel, AccentHex = "#64748B" }
                ],
                PipelineSteps =
                [
                    Step("0", "Intake & ELF", 100.0, "100%", $"{elfName} · Ref Archive",
                        detailKind: "intake",
                        summaryHeadline: $"{elfName} · Historical Reference Archive",
                        summaryNote: "Read-only historical PS2 reference archive.",
                        metrics:
                        [
                            Metric("Retail Boot ELF", elfName, "PS2 ELF binary", 100.0, "#93C5FD"),
                            Metric("Decomp Repository", Path.GetFileName(decompDir), $"{units.Count:N0} translation units", 100.0, "#CBD5E1"),
                            Metric("Truth Oracle (S1)", "Ref Archive", "Vintage reference matching", 100.0, "#10B981"),
                            Metric("Verify Toolchain", "Ref Matching (Archived)", "pal/progress.json", 100.0, "#6EE7B7")
                        ]),
                    Step("1", "Symbols & SDK", fnPct, $"{fnPct:0.0}%", $"{matchedFuncs:N0}/{totalFuncs:N0} syms",
                        detailKind: "symbols",
                        summaryHeadline: $"{matchedFuncs:N0} / {totalFuncs:N0} symbols mapped across {units.Count:N0} units",
                        summaryNote: "Symbol mapping and Sony SDK isolation tracked in historical reference archive.",
                        metrics:
                        [
                            Metric("Functions Named", $"{fnPct:0.0}%", $"{matchedFuncs:N0} of {totalFuncs:N0} functions", fnPct),
                            Metric("SDK Quarantined", $"{units.Count(u => u.Category == "sce"):N0} units", "Sony SCE units", null, "#10B981"),
                            Metric("Remaining Unnamed", $"{Math.Max(0, totalFuncs - matchedFuncs):N0}", "Unmatched functions", null, "#94A3B8")
                        ]),
                    Step("2", "Types & Structs", fnPct, $"{fnPct:0.0}%", $"{units.Count:N0} units",
                        detailKind: "types",
                        summaryHeadline: $"{units.Count:N0} translation units indexed",
                        summaryNote: "Measures clean typing across structs & globals discovered so far — this denominator grows as new subsystems are mapped in Stage 1.",
                        metrics:
                        [
                            Metric("Matched Functions", $"{fnPct:0.0}%", $"{matchedFuncs:N0} of {totalFuncs:N0}", fnPct)
                        ]),
                    Step("3", "Clean C", pct, $"{pct:0.00}%", $"{units.Count:N0} C units",
                        detailKind: "clean_c",
                        summaryHeadline: $"{units.Count:N0} translation units tracked",
                        summaryNote: "Reference C translation units from historical archive.",
                        metrics:
                        [
                            Metric("Authored C Units", $"{units.Count:N0}", "Tracked in pal/progress.json", pct),
                            Metric("Matched Code", $"{pct:0.00}%", $"{FormatBytes(matchedBytes)} / {FormatBytes(totalBytes)}", pct),
                            Metric("Readability Lint", "0", "Archived reference", null, "#10B981")
                        ]),
                    Step("4", "Ref Match", pct, $"{pct:0.00}%", $"{matchedFuncs:N0}/{totalFuncs:N0} fns",
                        detailKind: "verify",
                        summaryHeadline: $"{matchedFuncs:N0} / {totalFuncs:N0} functions matched ({pct:0.00}%)",
                        summaryNote: "Reference byte-matching verification snapshot.",
                        metrics:
                        [
                            Metric("Verified Code", $"{pct:0.00}%", $"{FormatBytes(matchedBytes)} / {FormatBytes(totalBytes)}", pct),
                            Metric("Matched Functions", $"{matchedFuncs:N0}", $"of {totalFuncs:N0} total", null, "#38BDF8"),
                            Metric("Shadow Checks / Err", "0", "0 mismatches", null, "#10B981")
                        ]),
                    BuildStage5DecompReadyStep(null, gameDir, title, isRefArchive: true)
                ],
                HeroCards =
                [
                    new() { Title = "Symbols & Quarantine", Value = $"{fnPct:0.0}%", Subtitle = $"{matchedFuncs:N0} / {totalFuncs:N0} symbols named", SecondarySubtitle = $"{units.Count} translation units", Percent = fnPct, AccentHex = StageColor(fnPct) },
                    new() { Title = "Decomp Progress (Ref)", Value = $"{pct:0.00}%", Subtitle = $"{matchedFuncs:N0} / {totalFuncs:N0} functions matched", SecondarySubtitle = $"{matchedBytes:N0} / {totalBytes:N0} B · Archived Reference", Percent = pct, AccentHex = StageColor(pct) },
                    new() { Title = "PC Port Ready", Value = "0.0%", Subtitle = "Historical reference repository", SecondarySubtitle = portLabel, Percent = 0, AccentHex = "#64748B" }
                ],
                Categories = [],
                ReadabilityRows =
                [
                    new() { Label = "Matched functions", ValueLabel = $"{fnPct:0.0}%", Detail = $"{matchedFuncs:N0} of {totalFuncs:N0}", Percent = fnPct }
                ],
                DebtPills = [new() { Label = "Ref archive", Count = 0 }],
                Units = units
            };
        }
        catch
        {
            return null;
        }
    }

    private GameCanvasSnapshot BuildFromScaffold(
        string title,
        string gameDir,
        string? decompDir,
        string elfName,
        string sdkLabel,
        string portLabel,
        PortBoilerplateReport portReport)
    {
        int totalFuncs = 0;
        long totalBytes = 0;
        int namedFuncs = 0;
        int sdkQuarantined = 0;
        int tuGroups = 0;
        int tuMulti = 0;
        var units = new List<UnitRow>();

        if (decompDir is not null)
        {
            string elfJson = Path.Combine(decompDir, "docs", "elf_summary.json");
            if (File.Exists(elfJson))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(elfJson));
                    var r = doc.RootElement;
                    totalFuncs = GetInt(r, "estimated_mips_stack_prologues");
                    totalBytes = GetLong(r, "size_bytes");
                }
                catch { }
            }

            string symPath = Path.Combine(decompDir, "config", "symbol_addrs.txt");
            if (File.Exists(symPath))
            {
                foreach (string line in File.ReadLines(symPath))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0 || line.TrimStart().StartsWith("//", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    string sym = line[..eq].Trim();
                    if (!AutoSymRegex.IsMatch(sym))
                    {
                        namedFuncs++;
                    }
                    if (line.Contains("sdk_quarantined", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("crt_quarantined", StringComparison.OrdinalIgnoreCase))
                    {
                        sdkQuarantined++;
                    }
                }
            }

            string tuPath = Path.Combine(decompDir, "build", "tu_groups.txt");
            if (File.Exists(tuPath))
            {
                foreach (string line in File.ReadLines(tuPath))
                {
                    if (!line.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 4 && int.TryParse(parts[2], out int fnCount))
                    {
                        tuGroups++;
                        if (fnCount > 1) tuMulti++;
                        if (units.Count < 80)
                        {
                            long start = ParseHex(parts[0]);
                            long end = ParseHex(parts[1]);
                            long sz = end > start ? end - start : 0;
                            units.Add(new UnitRow
                            {
                                Name = $"{parts[3]}..{parts[^1]}",
                                Category = "game",
                                SizeBytes = sz,
                                SizeLabel = FormatBytes(sz),
                                CodePct = 0,
                                CodeLabel = "0.0%",
                                FuncsLabel = "0.0%",
                                NamedLabel = "0.0%",
                                StatusLabel = "ASM span",
                                IsComplete = false
                            });
                        }
                    }
                }
            }
        }

        var (gameCFiles, gameCLines, sceCFiles, headerFiles) = decompDir is not null
            ? CountSourceTree(decompDir)
            : (0, 0, 0, 0);

        bool hasRecomp = Directory.Exists(Path.Combine(gameDir, "recomp", "src"))
            && Directory.EnumerateFiles(Path.Combine(gameDir, "recomp", "src"), "*.cpp", SearchOption.AllDirectories).Any();
        double intakePct = hasRecomp ? 100.0 : (decompDir is not null ? 50.0 : 0.0);
        int totalSdkCount = Math.Max(sdkQuarantined, CountQuarantinedSdkSymbols(decompDir));
        double namedPct = HonestPct(namedFuncs, Math.Max(totalFuncs, namedFuncs));
        double cleanCPct = HonestPct(gameCFiles + sceCFiles, Math.Max(tuGroups, 1));
        double verifiedPct = 0.0;
        double sdkPct = HonestPct(totalSdkCount, Math.Max(totalFuncs, 1));
        double portPct = HonestPct(portReport.WiredCount, portReport.TotalCount);
        int remainingHooks = Math.Max(0, portReport.TotalCount - portReport.WiredCount);
        string toolchain = decompDir is not null ? DetectToolchain(decompDir) : "Semantic C99 (Clang)";
        string repoName = decompDir is not null ? Path.GetFileName(decompDir) : "No decomp repo";

        long resolvedScaffoldBytes = totalBytes > 0 ? totalBytes : units.Sum(u => u.SizeBytes);
        return new GameCanvasSnapshot
        {
            PlatformId = Id,
            Title = title,
            Subtitle = $"{repoName} · {elfName} · {sdkLabel}",
            TotalCodeBytes = resolvedScaffoldBytes,
            Appraisal = new DecompAppraisalMetrics
            {
                IsExamined = totalFuncs > 0 || resolvedScaffoldBytes > 0,
                GameCodeBytes = resolvedScaffoldBytes,
                GameFunctions = Math.Max(0, totalFuncs - totalSdkCount),
                SdkFunctions = totalSdkCount,
                NamedFunctions = namedFuncs,
                AuthoredFiles = gameCFiles,
                MiddlewareTags = ParseMiddlewareTagsFromElfSummary(decompDir)
            },
            StatusBadge = $"{verifiedPct:0.00}% SEMANTIC · {portPct:0.0}% PC PORT",
            StatusAccentHex = portPct > 0 || namedPct > 0 ? "#38BDF8" : "#64748B",
            DataSourceNote = "Scaffold fallback (no summary.json)",
            ActionTag = "open_port_options",
            ActionLabel = "PC Port Options",
            DropdownPctLabel = portReport.PortName == "None" ? $"{verifiedPct:0.0}% Semantic" : $"{verifiedPct:0.0}% Semantic · {portPct:0.0}% Port",
            DropdownPctHex = StageColor(verifiedPct),
            PrimaryPctLabel = $"{verifiedPct:0.0}% Semantic",
            PrimaryPctHex = StageColor(verifiedPct),
            SecondaryPctLabel = portReport.PortName == "None" ? "" : $"{portPct:0.0}% Port",
            SecondaryPctHex = StageColor(portPct),
            PortReport = portReport,
            PlatformStrip =
            [
                new() { Label = "REPO", Value = repoName, AccentHex = "#CBD5E1" },
                new() { Label = "ELF", Value = elfName, AccentHex = "#93C5FD" },
                new() { Label = "SDK", Value = sdkLabel, AccentHex = "#CBD5E1" },
                new() { Label = "PORT", Value = portLabel, AccentHex = portLabel == "None" ? "#64748B" : "#6EE7B7" },
                new() { Label = "VERIFY", Value = toolchain, AccentHex = "#6EE7B7" }
            ],
            PipelineSteps =
            [
                Step("0", "Intake & Oracle", intakePct, $"{intakePct:0}%", hasRecomp ? $"{elfName} · PS2Recomp" : (decompDir is not null ? $"{elfName} · Pending S1" : "Not bootstrapped"),
                    detailKind: "intake",
                    summaryHeadline: hasRecomp ? $"{elfName} · PS2Recomp Oracle Active" : $"{elfName} · Scaffold Intake",
                    summaryNote: hasRecomp
                        ? "Retail ELF and untouched PS2Recomp oracle are present; run semantic_verify.py --observer to emit full summary telemetry."
                        : "Run ps2_decomp_bootstrap.py and PS2Recomp (S1) to establish the untouched truth oracle.",
                    metrics:
                    [
                        Metric("Retail Boot ELF", elfName, "Target PS2 executable", decompDir is not null ? 100.0 : 0.0, "#93C5FD"),
                        Metric("Decomp Repository", repoName, $"{tuGroups:N0} TU groups detected", decompDir is not null ? 100.0 : 0.0, "#CBD5E1"),
                        Metric("Truth Oracle (S1)", hasRecomp ? "PS2Recomp Ready" : "Pending S1", hasRecomp ? "recomp/src/ found" : "No recomp/src/*.cpp found", hasRecomp ? 100.0 : 0.0, hasRecomp ? "#10B981" : "#F59E0B"),
                        Metric("Verify Toolchain", toolchain, "Scaffold scan mode", null, "#6EE7B7")
                    ]),
                Step("1", "Symbols & SDK", namedPct, $"{namedPct:0.0}%", $"{namedFuncs:N0}/{Math.Max(totalFuncs, namedFuncs):N0} · {totalSdkCount:N0} SDK",
                    detailKind: "symbols",
                    summaryHeadline: $"{namedFuncs:N0} / {Math.Max(totalFuncs, namedFuncs):N0} functions named ({totalSdkCount:N0} SDK quarantined)",
                    summaryNote: "Parsed directly from config/symbol_addrs.txt and docs/elf_summary.json.",
                    metrics:
                    [
                        Metric("Functions Named", $"{namedPct:0.0}%", $"{namedFuncs:N0} of {Math.Max(totalFuncs, namedFuncs):N0} functions", namedPct),
                        Metric("SDK Quarantined", $"{totalSdkCount:N0}", "Sony lib*/CRT isolated", null, "#10B981"),
                        Metric("Remaining Unnamed", $"{Math.Max(0, totalFuncs - namedFuncs):N0}", "Unresolved functions", null, "#94A3B8")
                    ]),
                Step("2", "Types & Structs", 0.0, "0.0%", $"{headerFiles:N0} headers",
                    detailKind: "types",
                    summaryHeadline: $"{headerFiles:N0} header files scanned (no summary.json)",
                    summaryNote: "Measures clean typing across structs & globals discovered so far — this denominator grows as new subsystems are mapped in Stage 1.",
                    metrics:
                    [
                        Metric("Header Files", $"{headerFiles:N0}", "In src/game and src/sce", null, "#38BDF8")
                    ]),
                Step("3", "Clean C", cleanCPct, $"{cleanCPct:0.0}%", $"{gameCFiles + sceCFiles:N0} C files",
                    detailKind: "clean_c",
                    summaryHeadline: $"{gameCFiles} Game + {sceCFiles} SDK C files ({gameCLines:N0} lines)",
                    summaryNote: "Run semantic_verify.py to compile and lint authored C99 units.",
                    metrics:
                    [
                        Metric("Authored C Files", $"{gameCFiles + sceCFiles:N0}", $"{gameCFiles} game · {sceCFiles} SDK", cleanCPct),
                        Metric("TU Coverage", $"{cleanCPct:0.0}%", $"{gameCFiles + sceCFiles} of {Math.Max(tuGroups, 1):N0} TU groups", cleanCPct),
                        Metric("Readability Lint", "Not run", "Run semantic_verify.py", null, "#94A3B8")
                    ]),
                Step("4", "Oracle Verify", verifiedPct, $"{verifiedPct:0.00}%", "0 bridged",
                    detailKind: "verify",
                    summaryHeadline: "0 functions shadow-verified yet",
                    summaryNote: "Add verified overrides via semantic_bridge_gen.py and run semantic_verify.py --observer.",
                    metrics:
                    [
                        Metric("Verified Code", $"{verifiedPct:0.00}%", $"0 / {FormatBytes(totalBytes)}", verifiedPct),
                        Metric("Oracle-Bridged Fns", "0", "No overrides recorded", null, "#94A3B8"),
                        Metric("Shadow Checks / Err", "0", "0 mismatches", null, "#10B981")
                    ]),
                BuildStage5DecompReadyStep(null, gameDir, title)
            ],
            HeroCards =
            [
                new() { Title = "Symbols & Quarantine", Value = $"{namedPct:0.0}%", Subtitle = $"{namedFuncs:N0} / {Math.Max(totalFuncs, namedFuncs):N0} functions named", SecondarySubtitle = $"{totalSdkCount:N0} SDK quarantined ({sdkPct:0.0}%)", Percent = namedPct, AccentHex = StageColor(namedPct) },
                new() { Title = "Semantic Decomp", Value = "0.00%", Subtitle = $"{gameCFiles} Game + {sceCFiles} SDK C files ({gameCLines:N0} lines)", SecondarySubtitle = $"0 / {totalBytes:N0} B ELF · {tuGroups:N0} TU groups", Percent = verifiedPct, AccentHex = StageColor(verifiedPct) },
                new() { Title = "PC Port Ready", Value = $"{portPct:0.0}%", Subtitle = portReport.PortName == "None" ? "No PC port repository" : $"{portReport.WiredCount} / {portReport.TotalCount} hooks wired · {remainingHooks} remaining", SecondarySubtitle = portReport.PortName == "None" ? (hasRecomp ? "PS2Recomp Oracle Ready" : "Not initialized") : portReport.PortName, Percent = portPct, AccentHex = StageColor(portPct) }
            ],
            Categories = [],
            ReadabilityRows =
            [
                new() { Label = "Structs recovered", ValueLabel = "0.0%", Detail = "0 of 0", Percent = 0 },
                new() { Label = "Game C files authored", ValueLabel = $"{cleanCPct:0.0}%", Detail = $"{gameCFiles} of {tuGroups:N0} units", Percent = cleanCPct }
            ],
            DebtPills =
            [
                new() { Label = "Clang C99 units", Count = gameCFiles },
                new() { Label = "Oracle overrides", Count = 0 }
            ],
            Units = units
        };
    }

    private static int CountQuarantinedSdkSymbols(string? decompDir)
    {
        if (string.IsNullOrEmpty(decompDir)) return 0;
        string symPath = Path.Combine(decompDir, "config", "symbol_addrs.txt");
        if (!File.Exists(symPath)) return 0;

        int count = 0;
        bool beforeGameSection = true;
        try
        {
            foreach (string rawLine in File.ReadLines(symPath))
            {
                string trimmed = rawLine.TrimStart();
                if (trimmed.StartsWith("// game:", StringComparison.OrdinalIgnoreCase))
                {
                    beforeGameSection = false;
                    continue;
                }
                if (trimmed.StartsWith("//", StringComparison.Ordinal) || !trimmed.Contains('='))
                {
                    continue;
                }
                if (trimmed.Contains("sdk_quarantined", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Contains("crt_quarantined", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Contains("masked_sdk", StringComparison.OrdinalIgnoreCase)
                    || (beforeGameSection && trimmed.Contains("= 0x", StringComparison.OrdinalIgnoreCase)))
                {
                    count++;
                }
            }
        }
        catch { }
        return count;
    }

    private static string? FindDecompRepo(string gameDir)
    {
        string[] preferred = ["kfiv-decomp", "er-decomp", "sta-decomp", "decomp"];
        foreach (string name in preferred)
        {
            string p = Path.Combine(gameDir, name);
            if (Directory.Exists(p)) return p;
        }
        return Directory.GetDirectories(gameDir, "*-decomp").FirstOrDefault();
    }

    private static string? FindPortRepo(string gameDir)
    {
        string[] preferred = ["holyland", "island-of-no-return", "abyss"];
        foreach (string name in preferred)
        {
            string p = Path.Combine(gameDir, name);
            if (Directory.Exists(p)) return p;
        }
        return Directory.GetDirectories(gameDir)
            .FirstOrDefault(d => File.Exists(Path.Combine(d, "CMakeLists.txt")) && Directory.Exists(Path.Combine(d, "port")));
    }

    private static string DetectElfId(string? decompDir, string gameDir)
    {
        if (decompDir is not null)
        {
            string elfSummary = Path.Combine(decompDir, "docs", "elf_summary.json");
            if (File.Exists(elfSummary))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(elfSummary));
                    string name = GetStr(doc.RootElement, "elf_name");
                    if (!string.IsNullOrEmpty(name)) return name;
                }
                catch { }
            }

            foreach (string docFile in new[] { Path.Combine(decompDir, "README.md"), Path.Combine(decompDir, "docs", "ROADMAP.md") })
            {
                if (!File.Exists(docFile)) continue;
                var m = ElfIdRegex.Match(File.ReadAllText(docFile));
                if (m.Success) return m.Groups[1].Value;
            }
        }

        return "PS2 ELF";
    }

    private static string DetectSdk(string? decompDir)
    {
        if (decompDir is null) return "Sony PS2 SDK";
        foreach (string f in new[] { Path.Combine(decompDir, "src", "sce", "README.md"), Path.Combine(decompDir, "README.md"), Path.Combine(decompDir, "docs", "ROADMAP.md") })
        {
            if (!File.Exists(f)) continue;
            string text = File.ReadAllText(f);
            var m = SdkRegex.Match(text);
            if (m.Success)
            {
                return $"PS2 SDK {m.Groups[1].Value.Trim()}";
            }
        }
        return "Sony PS2 SDK";
    }

    private static string DetectToolchain(string decompDir)
    {
        if (File.Exists(Path.Combine(decompDir, "config", "decomp_mode.json"))
            || File.Exists(Path.Combine(decompDir, "config", "semantic_overrides.json")))
        {
            return "Semantic C99 + Oracle";
        }
        return "Semantic C99 (Clang)";
    }

    private static (int gameC, int gameLines, int sceC, int headers) CountSourceTree(string decompDir)
    {
        string gameDir = Path.Combine(decompDir, "src", "game");
        string sceDir = Path.Combine(decompDir, "src", "sce");
        int gameC = 0, gameLines = 0, sceC = 0, headers = 0;

        if (Directory.Exists(gameDir))
        {
            foreach (string f in Directory.EnumerateFiles(gameDir, "*.c", SearchOption.AllDirectories))
            {
                gameC++;
                try { gameLines += File.ReadLines(f).Count(); } catch { }
            }
            headers += Directory.EnumerateFiles(gameDir, "*.h", SearchOption.AllDirectories).Count();
        }
        if (Directory.Exists(sceDir))
        {
            sceC = Directory.EnumerateFiles(sceDir, "*.c", SearchOption.AllDirectories).Count();
            headers += Directory.EnumerateFiles(sceDir, "*.h", SearchOption.AllDirectories).Count();
        }

        return (gameC, gameLines, sceC, headers);
    }

    private static void AddCov(List<ReadabilityRow> rows, string label, long done, long total)
    {
        if (total <= 0)
        {
            rows.Add(new ReadabilityRow { Label = label, ValueLabel = "0.0%", Detail = "0 of 0", Percent = 0 });
            return;
        }
        double pct = Pct(done, total);
        rows.Add(new ReadabilityRow
        {
            Label = label,
            ValueLabel = $"{pct:0.0}%",
            Detail = $"{done:N0} of {total:N0}",
            Percent = pct
        });
    }

    private static long ParseHex(string hex)
        => long.TryParse(hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? hex[2..] : hex,
            System.Globalization.NumberStyles.HexNumber, null, out long val) ? val : 0;

    private static long GetLong(JsonElement el, string prop, long fallback = 0)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.TryGetInt64(out long n) ? n : fallback;

    private static int GetInt(JsonElement el, string prop, int fallback = 0)
        => (int)GetLong(el, prop, fallback);

    private static string GetStr(JsonElement el, string prop, string fallback = "")
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? fallback)
            : fallback;
}
