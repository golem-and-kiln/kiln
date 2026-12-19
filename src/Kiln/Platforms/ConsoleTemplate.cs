using System.Text.Json;
using Avalonia.Controls;
using DecompObserver.Models;
using DecompObserver.Views;

namespace DecompObserver.Platforms;

/// <summary>
/// Boilerplate template for adding a new console tab to DecompObserver (e.g., GameCube, N64, PSP, Dreamcast).
///
/// How to onboard a new console cleanly without coupling to existing platforms:
/// 1. Copy this file to Platforms/&lt;Console&gt;PlatformProvider.cs (e.g., N64PlatformProvider.cs).
/// 2. Set Id, DisplayName, ShortBadge, and AccentHex (for example: "n64", "N64", "N64", "#22C55E").
/// 3. Implement ScanGames(string hubRoot) to inspect &lt;hubRoot&gt;/&lt;ConsoleFolder&gt;/games/* and map metrics
///    onto the 6 standard KF4 GameCanvasSnapshot hero cards, 2 category bars, readability coverage, debt pills,
///    and unit rows.
/// 4. Optionally clone Views/Ps1PlatformView.axaml(.cs) as Views/&lt;Console&gt;PlatformView.axaml(.cs) if the console
///    needs console-specific quick actions (ROM info, overlay inspector, controller manager, etc.).
/// 5. Register one line in Platforms/PlatformRegistry.cs: CreateDefaultProviders().
/// </summary>
public abstract class ConsoleBoilerplateProvider : IPlatformProvider
{
    public abstract string Id { get; }
    public abstract string DisplayName { get; }
    public abstract string ShortBadge { get; }
    public abstract string AccentHex { get; }

    public abstract IReadOnlyList<GameCanvasSnapshot> ScanGames(string hubRoot);

    public abstract GameCanvasSnapshot ScanGameDirectory(string title, string gameDir, ProjectSlotMap? slotOverrides = null);

    protected static string? ResolveOverrideDir(string gameDir, string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return null;
        string full = Path.IsPathRooted(rawPath.Trim())
            ? Path.GetFullPath(rawPath.Trim())
            : Path.GetFullPath(Path.Combine(gameDir, rawPath.Trim()));
        return Directory.Exists(full) ? full : null;
    }

    protected static string? ResolveOverrideFile(string gameDir, string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return null;
        string full = Path.IsPathRooted(rawPath.Trim())
            ? Path.GetFullPath(rawPath.Trim())
            : Path.GetFullPath(Path.Combine(gameDir, rawPath.Trim()));
        return File.Exists(full) ? full : null;
    }

    public virtual Control CreatePlatformView(Action<string, GameCanvasSnapshot> onAction)
    {
        return new KfCanvasView();
    }

    public virtual void BindSnapshot(Control view, GameCanvasSnapshot snapshot)
    {
        if (view is KfCanvasView canvas)
        {
            canvas.Bind(snapshot);
        }
    }

    protected static double Pct(long part, long whole)
        => whole > 0 ? Math.Clamp(100.0 * part / whole, 0.0, 100.0) : 0.0;

    protected static double HonestPct(long done, long total, int decimals = 1)
    {
        if (total <= 0) return 0.0;
        if (done >= total) return 100.0;
        double raw = Math.Clamp(100.0 * done / total, 0.0, 100.0);
        return decimals <= 1 ? Math.Min(raw, 99.94) : Math.Min(raw, 99.994);
    }

    protected static string StageColor(double pct)
    {
        if (pct >= 100.0) return "#10B981";
        if (pct > 0.0) return "#38BDF8";
        return "#64748B";
    }

    protected static PipelineStep Step(
        string num,
        string label,
        double pct,
        string valueText,
        string detail,
        string detailKind = "intake",
        string summaryHeadline = "",
        string summaryNote = "",
        List<StepDetailMetric>? metrics = null)
        => new()
        {
            StepNumber = num,
            Label = label,
            Value = valueText,
            Detail = detail,
            Percent = pct,
            AccentHex = StageColor(pct),
            DetailKind = detailKind,
            SummaryHeadline = summaryHeadline,
            SummaryNote = summaryNote,
            Metrics = metrics ?? []
        };

    protected static StepDetailMetric Metric(
        string label,
        string value,
        string detail = "",
        double? pct = null,
        string? accentHex = null)
        => new()
        {
            Label = label,
            Value = value,
            Detail = detail,
            Percent = pct,
            AccentHex = accentHex ?? (pct.HasValue ? StageColor(pct.Value) : "#94A3B8")
        };

    protected static double ComputeStrictCompletePct(
        double typesPct,
        double cleanCPct,
        double verifiedPct,
        double usabilityPct)
    {
        if (cleanCPct <= 0.0 && verifiedPct <= 0.0) return 0.0;
        double core = Math.Min(cleanCPct, verifiedPct);
        double raw = core * (0.65
            + 0.20 * (Math.Clamp(usabilityPct, 0.0, 100.0) / 100.0)
            + 0.15 * (Math.Clamp(typesPct, 0.0, 100.0) / 100.0));
        if (raw >= 99.95 && !(cleanCPct >= 100.0 && verifiedPct >= 100.0 && usabilityPct >= 100.0 && typesPct >= 100.0))
        {
            return 99.9;
        }
        return Math.Clamp(raw, 0.0, 100.0);
    }

    protected static double ComputeHonestTypesPct(
        double namedPct,
        long recStructs,
        long totStructs,
        long namedFields,
        long totFields,
        long namedGlobals,
        long totGlobals,
        long todoFields)
    {
        long confirmedFields = Math.Max(0, namedFields - Math.Max(0, todoFields));
        double discoveredTypesPct = HonestPct(recStructs + confirmedFields + namedGlobals, totStructs + totFields + totGlobals);
        double weighted = namedPct >= 100.0 ? discoveredTypesPct : Math.Round(discoveredTypesPct * (namedPct / 100.0), 1);
        if (todoFields > 0 || (totFields > 0 && namedFields < totFields))
        {
            weighted = Math.Min(weighted, 99.0);
        }
        return Math.Clamp(weighted, 0.0, 100.0);
    }

    protected static double ComputeStage4OraclePct(
        double verifiedPct,
        long oracleOverrides,
        long shadowCalls,
        long shadowMismatches,
        bool isSemantic)
    {
        if (!isSemantic) return verifiedPct;
        if (shadowMismatches > 0) return Math.Min(verifiedPct, 95.0);
        if (verifiedPct >= 99.95 && shadowCalls == 0)
        {
            return oracleOverrides > 0 ? 90.0 : 85.0;
        }
        return verifiedPct;
    }

    protected static long ResolveStudioTotalFuncs(JsonElement root, long fallbackTotalFuncs)
    {
        if (root.TryGetProperty("categories", out var catArr) && catArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in catArr.EnumerateArray())
            {
                if (c.ValueKind == JsonValueKind.Object
                    && c.TryGetProperty("id", out var idEl)
                    && idEl.ValueKind == JsonValueKind.String
                    && string.Equals(idEl.GetString(), "game", StringComparison.OrdinalIgnoreCase)
                    && c.TryGetProperty("measures", out var cm)
                    && cm.ValueKind == JsonValueKind.Object
                    && cm.TryGetProperty("total_functions", out var tfEl)
                    && tfEl.TryGetInt64(out long gameTotalFuncs)
                    && gameTotalFuncs > 0)
                {
                    return gameTotalFuncs;
                }
            }
        }
        return fallbackTotalFuncs;
    }

    protected static (long CodeBytes, long Funcs) ExtractCategoryMeasures(JsonElement root, params string[] categoryIds)
    {
        if (!root.TryGetProperty("categories", out var catArr) || catArr.ValueKind != JsonValueKind.Array)
        {
            return (0L, 0L);
        }
        long code = 0L;
        long funcs = 0L;
        foreach (var c in catArr.EnumerateArray())
        {
            if (c.ValueKind != JsonValueKind.Object
                || !c.TryGetProperty("id", out var idEl)
                || idEl.ValueKind != JsonValueKind.String)
            {
                continue;
            }
            string id = idEl.GetString() ?? "";
            if (!categoryIds.Any(cid => string.Equals(id, cid, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            if (c.TryGetProperty("measures", out var cm) && cm.ValueKind == JsonValueKind.Object)
            {
                code += ReadLong(cm, "total_code");
                funcs += ReadLong(cm, "total_functions");
            }
        }
        return (code, funcs);
    }

    protected static (int Passed, int Total) ReadPolishGates(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("polish", out var p)
            && p.ValueKind == JsonValueKind.Object)
        {
            int passed = (int)ReadLong(p, "gates_passed");
            int total = (int)ReadLong(p, "gates_total");
            return (passed, total);
        }
        return (0, 0);
    }

    protected static List<string> ParseMiddlewareTagsFromElfSummary(string? decompDir)
    {
        var tags = new List<string>();
        if (string.IsNullOrWhiteSpace(decompDir)) return tags;
        string elfSummaryPath = Path.Combine(decompDir, "docs", "elf_summary.json");
        if (!File.Exists(elfSummaryPath)) return tags;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(elfSummaryPath));
            if (!doc.RootElement.TryGetProperty("detected_sdk_markers", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return tags;
            }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddTag(string label)
            {
                if (seen.Add(label)) tags.Add(label);
            }
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) continue;
                string m = (item.GetString() ?? "").Trim();
                if (m.Length == 0) continue;
                if (m.Equals("Rw", StringComparison.OrdinalIgnoreCase) || m.Equals("Rp", StringComparison.OrdinalIgnoreCase) || m.Contains("RenderWare", StringComparison.OrdinalIgnoreCase))
                    AddTag("RenderWare");
                else if (m.StartsWith("adx", StringComparison.OrdinalIgnoreCase) || m.Equals("cri", StringComparison.OrdinalIgnoreCase))
                    AddTag("CRI ADX");
                else if (m.StartsWith("hk", StringComparison.OrdinalIgnoreCase) || m.Contains("havok", StringComparison.OrdinalIgnoreCase))
                    AddTag("Havok");
                else if (m.Contains("lua", StringComparison.OrdinalIgnoreCase))
                    AddTag("Lua");
                else if (m.Contains("bink", StringComparison.OrdinalIgnoreCase))
                    AddTag("Bink");
                else if (m.Contains("fmod", StringComparison.OrdinalIgnoreCase))
                    AddTag("FMOD");
                else if (m.Contains("scream", StringComparison.OrdinalIgnoreCase))
                    AddTag("SCREAM Audio");
            }
        }
        catch { }
        return tags;
    }

    protected static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        if (bytes >= 1_048_576) return $"{bytes / 1_048_576.0:0.##} MB";
        if (bytes >= 1024) return $"{bytes / 1024.0:0.#} KB";
        return $"{bytes:N0} B";
    }

    protected static PipelineStep BuildStage5DecompReadyStep(
        JsonElement? summaryRoot,
        string gameDir,
        string gameTitle,
        bool isRefArchive = false)
    {
        string hubRoot = ResolveHubRootFromGameDir(gameDir);
        string exportDir = Services.PublishSanitizerService.GetExportDir(hubRoot, gameTitle);
        bool liveExportReady = IsCleanExportDirPresent(exportDir);

        if (summaryRoot is JsonElement root
            && root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("polish", out var p)
            && p.ValueKind == JsonValueKind.Object)
        {
            double pct = p.TryGetProperty("percent", out var pctEl) && pctEl.TryGetDouble(out double dv)
                ? Math.Clamp(dv, 0.0, 100.0)
                : 0.0;
            bool jsonReady = p.TryGetProperty("ready", out var rEl) && rEl.ValueKind == JsonValueKind.True;
            long hexGlobals = ReadLong(p, "hex_globals");
            long hexFuncRefs = ReadLong(p, "hex_func_refs");
            long ptrCasts = ReadLong(p, "ptr_cast_helpers");
            long oversized = ReadLong(p, "oversized_files");
            long maxLines = ReadLong(p, "max_file_lines");
            long cCount = ReadLong(p, "c_file_count");
            bool jsonExportReady = p.TryGetProperty("export_ready", out var erEl) && erEl.ValueKind == JsonValueKind.True;
            bool exportReady = jsonExportReady || liveExportReady;
            int gatesTotal = (int)Math.Max(1, ReadLong(p, "gates_total", 5));
            bool modularOk = cCount > 0 && oversized == 0;
            int gatesPassed = (hexGlobals == 0 ? 1 : 0)
                + (hexFuncRefs == 0 ? 1 : 0)
                + (ptrCasts == 0 ? 1 : 0)
                + (modularOk ? 1 : 0)
                + (exportReady ? 1 : 0);
            if (!jsonExportReady && liveExportReady && gatesTotal == 5)
            {
                // Live export happened after last semantic_verify run: reflect honest updated export gate
                double basePct = 100.0;
                if (root.TryGetProperty("measures", out var m))
                {
                    long tc = ReadLong(m, "total_code");
                    long mc = ReadLong(m, "semantic_verified_code", ReadLong(m, "matched_code"));
                    if (tc > 0) basePct = Math.Min(100.0, Math.Round(100.0 * mc / tc, 2));
                }
                pct = Math.Clamp(Math.Round((basePct / 100.0) * (gatesPassed / 5.0) * 100.0, 2), 0.0, 100.0);
            }
            bool ready = (jsonReady || (pct >= 99.9 && gatesPassed == gatesTotal)) && exportReady;

            return Step("5", "Decomp Ready", pct, $"{pct:0.0}%",
                $"{gatesPassed}/{gatesTotal} checks · {(exportReady ? "Exported" : "Not exported")}",
                detailKind: "publish",
                summaryHeadline: ready
                    ? "100% Decomp Ready — clean, modular, and exported for GitHub"
                    : $"{gatesPassed}/{gatesTotal} cleanup & export checks complete",
                summaryNote: "Final readiness check: all variables and functions given real names, raw pointer helpers removed, code split into clean topic files, and a copyright-safe GitHub repo exported.",
                metrics:
                [
                    Metric("Named Variables",
                        hexGlobals == 0 ? "Pass" : $"{hexGlobals:N0} left",
                        hexGlobals == 0 ? "Every global variable has a real name" : "Variables still named with memory addresses",
                        hexGlobals == 0 ? 100.0 : 0.0, hexGlobals == 0 ? "#10B981" : "#F59E0B"),
                    Metric("Named Functions",
                        hexFuncRefs == 0 ? "Pass" : $"{hexFuncRefs:N0} left",
                        hexFuncRefs == 0 ? "No leftover auto-named func_ references" : "Auto-named func_ calls or comments left",
                        hexFuncRefs == 0 ? 100.0 : 0.0, hexFuncRefs == 0 ? "#10B981" : "#F59E0B"),
                    Metric("Clean Pointers",
                        ptrCasts == 0 ? "Pass" : $"{ptrCasts:N0} left",
                        ptrCasts == 0 ? "No raw memory-address cast helpers" : "Raw address-to-pointer helpers left",
                        ptrCasts == 0 ? 100.0 : 0.0, ptrCasts == 0 ? "#10B981" : "#F59E0B"),
                    Metric("Organized Files",
                        modularOk ? $"{cCount:N0} Files" : (cCount == 0 ? "0 Files" : $"{oversized:N0} too large"),
                        modularOk ? $"Split cleanly by topic (max {maxLines:N0} lines)" : $"Max {maxLines:N0} lines — oversized files need splitting",
                        modularOk ? 100.0 : 0.0, modularOk ? "#10B981" : "#F59E0B"),
                    Metric("GitHub Export",
                        exportReady ? "Ready" : "Not exported",
                        exportReady ? "Clean, copyright-safe repo ready to upload" : "Run Golem.exe --export-decomp to create",
                        exportReady ? 100.0 : 0.0, exportReady ? "#10B981" : "#F59E0B")
                ]);
        }

        double refPct = (isRefArchive && liveExportReady) ? 100.0 : 0.0;
        string refHeadline = isRefArchive
            ? (liveExportReady ? "Reference archive exported cleanly" : "Reference archive — run --export-decomp when ready")
            : "Pending Stage 5 polish & sanitized export";
        string refNote = isRefArchive
            ? "Historical reference archive; run Golem.exe --export-decomp when ready."
            : "Complete Stage 3–4 C99 verification, run human-readability polish, and generate the sanitized GitHub export.";
        return Step("5", "Decomp Ready", refPct, $"{refPct:0.0}%",
            liveExportReady ? "Sanitized export ready" : (isRefArchive ? "Ref archive · Not exported" : "Pending polish & export"),
            detailKind: "publish",
            summaryHeadline: refHeadline,
            summaryNote: refNote,
            metrics:
            [
                Metric("Polish Gate", isRefArchive ? "Ref Archive" : "Pending", "Run semantic_verify.py for polish audit", null, "#94A3B8"),
                Metric("GitHub Export", liveExportReady ? "Ready" : "Missing",
                    liveExportReady ? $"exports/{Services.PublishSanitizerService.GetGameSlug(gameTitle)}-decomp" : "Run Golem.exe --export-decomp",
                    liveExportReady ? 100.0 : 0.0, liveExportReady ? "#10B981" : "#F59E0B")
            ]);
    }

    private static string ResolveHubRootFromGameDir(string gameDir)
    {
        if (!string.IsNullOrWhiteSpace(gameDir))
        {
            DirectoryInfo? parent = Directory.GetParent(gameDir);
            if (parent is not null && string.Equals(parent.Name, "semantic", StringComparison.OrdinalIgnoreCase) && parent.Parent is not null)
            {
                return parent.Parent.FullName;
            }
        }
        return Services.ToolchainManagerService.ResolveGolemRoot();
    }

    private static bool IsCleanExportDirPresent(string exportDir)
        => Directory.Exists(exportDir)
           && File.Exists(Path.Combine(exportDir, "README.md"))
           && File.Exists(Path.Combine(exportDir, ".gitignore"))
           && Directory.Exists(Path.Combine(exportDir, "src"));

    private static long ReadLong(JsonElement el, string prop, long fallback = 0)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.TryGetInt64(out long n) ? n : fallback;
}
