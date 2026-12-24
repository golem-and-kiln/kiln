using System.Globalization;
using System.Text;
using System.Text.Json;
using DecompObserver.Models;

namespace DecompObserver.Services;

public static class FullRunPromptService
{
    private sealed class DecompTelemetrySnapshot
    {
        public bool HasSummaryJson { get; set; }
        public string? ElfName { get; set; }
        public double CompleteCodePct { get; set; }
        public int SemanticFns { get; set; }
        public int TotalFns { get; set; }
        public int NamedFns { get; set; }
        public int GameMatchedFns { get; set; }
        public int GameTotalFns { get; set; }
        public long StudioCodeBytes { get; set; }
        public int EngineQuarantinedFns { get; set; }
        public long EngineQuarantinedCodeBytes { get; set; }
        public int SdkQuarantinedFns { get; set; }
        public long SdkCodeBytes { get; set; }
        public long FullBinaryCodeBytes => StudioCodeBytes + EngineQuarantinedCodeBytes + SdkCodeBytes;
        public bool HasEngineQuarantine => EngineQuarantinedFns > 0 || EngineQuarantinedCodeBytes > 0;
        public int ClangCleanFiles { get; set; }
        public int ClangTotalFiles { get; set; }
        public int LintFindings { get; set; }
        public int UnresolvedExterns { get; set; }
        public int NulCorruptFiles { get; set; }
        public int OracleVerifiedFns { get; set; }
        public int OracleShadowFns { get; set; }
        public int OracleTraceOnlyFns { get; set; }
        public int OracleShadowCalls { get; set; }
        public int OracleShadowMismatches { get; set; }
        public int PolishGatesPassed { get; set; }
        public int PolishGatesTotal { get; set; }
        public int PtrCastHelpers { get; set; }
        public int OversizedFiles { get; set; }
        public string? VerifyIncrementalPath { get; set; }
        public string? OracleAdaptersPath { get; set; }
        public bool HasGlobalsCoreDir { get; set; }
        public bool IsResuming => HasSummaryJson && (SemanticFns > 0 || ClangTotalFiles > 0);
    }

    private static bool LooksLikeKilnRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return false;
        }
        return File.Exists(Path.Combine(path, "Kiln.exe"))
            || File.Exists(Path.Combine(path, "FOR_AGENTS.md"))
            || Directory.Exists(Path.Combine(path, "agent_docs"))
            || Directory.Exists(Path.Combine(path, "toolchain"));
    }

    private static string ResolveKilnRoot(string hubRoot, ToolchainManagerService? toolchain)
    {
        string?[] candidates =
        [
            toolchain?.GolemRoot,
            hubRoot,
            ToolchainManagerService.ResolveGolemRoot()
        ];
        foreach (string? candidate in candidates)
        {
            if (LooksLikeKilnRoot(candidate))
            {
                return Path.GetFullPath(candidate!);
            }
        }
        foreach (string? candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }
        return Directory.GetCurrentDirectory();
    }

    private static string ResolveKilnExePath(string kilnRoot) => Path.Combine(kilnRoot, OperatingSystem.IsWindows() ? "Kiln.exe" : "Kiln");

    private static string ResolveExportDir(string kilnRoot, string semanticDir, string title)
    {
        string exportRoot = kilnRoot;
        if (!string.IsNullOrWhiteSpace(semanticDir))
        {
            try
            {
                DirectoryInfo? semParent = Directory.GetParent(semanticDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (semParent is not null
                    && string.Equals(semParent.Name, "semantic", StringComparison.OrdinalIgnoreCase)
                    && semParent.Parent is DirectoryInfo gParent
                    && gParent.Exists)
                {
                    exportRoot = gParent.FullName;
                }
            }
            catch
            {
            }
        }
        return Path.Combine(exportRoot, "exports", PublishSanitizerService.GetGameSlug(title) + "-decomp");
    }

    private static DecompTelemetrySnapshot? TryReadDecompTelemetry(string decompDir)
    {
        if (string.IsNullOrWhiteSpace(decompDir) || !Directory.Exists(decompDir))
        {
            return null;
        }

        var snap = new DecompTelemetrySnapshot();
        string verifyInc = Path.Combine(decompDir, "build", "verify_incremental.ps1");
        if (File.Exists(verifyInc))
        {
            snap.VerifyIncrementalPath = verifyInc;
        }
        string adapters = Path.Combine(decompDir, "build", "stage4_oracle_adapters.c");
        if (File.Exists(adapters))
        {
            snap.OracleAdaptersPath = adapters;
        }
        string globalsCoreDir = Path.Combine(decompDir, "src", "game", "core");
        if (Directory.Exists(globalsCoreDir))
        {
            try
            {
                snap.HasGlobalsCoreDir = Directory.EnumerateFiles(globalsCoreDir, "globals_*.c", SearchOption.TopDirectoryOnly).Any();
            }
            catch
            {
            }
        }

        string summaryPath = Path.Combine(decompDir, "docs", "progress", "summary.json");
        if (!File.Exists(summaryPath))
        {
            return snap;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(summaryPath));
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return snap;
            }

            snap.HasSummaryJson = true;
            snap.ElfName = TryGetJsonString(root, "elf") ?? TryGetJsonString(root, "rom_id");

            if (root.TryGetProperty("measures", out JsonElement measures) && measures.ValueKind == JsonValueKind.Object)
            {
                snap.CompleteCodePct = TryGetJsonDouble(measures, "complete_code_percent");
                snap.SemanticFns = TryGetJsonInt(measures, "semantic_verified_functions");
                snap.TotalFns = TryGetJsonInt(measures, "total_functions");
                snap.NamedFns = TryGetJsonInt(measures, "named_functions");
                snap.StudioCodeBytes = TryGetJsonLong(measures, "total_code");
                snap.EngineQuarantinedFns = TryGetJsonInt(measures, "engine_quarantined_functions");
                snap.EngineQuarantinedCodeBytes = TryGetJsonLong(measures, "engine_quarantined_code");
                snap.OracleVerifiedFns = TryGetJsonInt(measures, "oracle_verified_functions");
                snap.OracleShadowFns = TryGetJsonInt(measures, "oracle_shadow_functions");
                snap.OracleTraceOnlyFns = TryGetJsonInt(measures, "oracle_trace_only_functions");
                snap.OracleShadowCalls = TryGetJsonInt(measures, "oracle_shadow_calls");
                snap.OracleShadowMismatches = TryGetJsonInt(measures, "oracle_shadow_mismatches");
            }

            if (root.TryGetProperty("categories", out JsonElement categories) && categories.ValueKind == JsonValueKind.Array)
            {
                int catEngineFns = 0;
                long catEngineBytes = 0;
                foreach (JsonElement cat in categories.EnumerateArray())
                {
                    if (cat.ValueKind != JsonValueKind.Object) continue;
                    string? catId = TryGetJsonString(cat, "id");
                    if (!cat.TryGetProperty("measures", out JsonElement catMeasures) || catMeasures.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }
                    if (string.Equals(catId, "game", StringComparison.OrdinalIgnoreCase))
                    {
                        snap.GameMatchedFns = TryGetJsonInt(catMeasures, "matched_functions");
                        snap.GameTotalFns = TryGetJsonInt(catMeasures, "total_functions");
                        if (snap.StudioCodeBytes <= 0)
                        {
                            snap.StudioCodeBytes = TryGetJsonLong(catMeasures, "total_code");
                        }
                    }
                    else if (string.Equals(catId, "engine", StringComparison.OrdinalIgnoreCase)
                             || string.Equals(catId, "middleware", StringComparison.OrdinalIgnoreCase))
                    {
                        catEngineFns += TryGetJsonInt(catMeasures, "total_functions");
                        catEngineBytes += TryGetJsonLong(catMeasures, "total_code");
                    }
                    else
                    {
                        snap.SdkQuarantinedFns += TryGetJsonInt(catMeasures, "total_functions");
                        snap.SdkCodeBytes += TryGetJsonLong(catMeasures, "total_code");
                    }
                }
                if (catEngineFns > 0)
                {
                    snap.EngineQuarantinedFns = catEngineFns;
                }
                if (catEngineBytes > 0)
                {
                    snap.EngineQuarantinedCodeBytes = catEngineBytes;
                }
            }

            if (root.TryGetProperty("authored_c", out JsonElement authored) && authored.ValueKind == JsonValueKind.Object)
            {
                snap.ClangTotalFiles = TryGetJsonInt(authored, "files");
                snap.ClangCleanFiles = TryGetJsonInt(authored, "clean_files");
                snap.LintFindings = TryGetJsonInt(authored, "lint_findings");
                snap.UnresolvedExterns = TryGetJsonInt(authored, "unresolved_extern_unique");
                snap.NulCorruptFiles = TryGetJsonInt(authored, "nul_corrupt_files");
            }

            if (root.TryGetProperty("polish", out JsonElement polish) && polish.ValueKind == JsonValueKind.Object)
            {
                snap.PolishGatesPassed = TryGetJsonInt(polish, "gates_passed");
                snap.PolishGatesTotal = TryGetJsonInt(polish, "gates_total");
                snap.PtrCastHelpers = TryGetJsonInt(polish, "ptr_cast_helpers");
                snap.OversizedFiles = TryGetJsonInt(polish, "oversized_files");
            }
        }
        catch
        {
        }

        return snap;
    }

    private static string? TryGetJsonString(JsonElement obj, string propName)
    {
        if (obj.TryGetProperty(propName, out JsonElement val) && val.ValueKind == JsonValueKind.String)
        {
            string? s = val.GetString();
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        }
        return null;
    }

    private static int TryGetJsonInt(JsonElement obj, string propName)
    {
        if (obj.TryGetProperty(propName, out JsonElement val))
        {
            if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out int i)) return i;
            if (val.ValueKind == JsonValueKind.Number && val.TryGetDouble(out double d)) return (int)Math.Round(d);
        }
        return 0;
    }

    private static long TryGetJsonLong(JsonElement obj, string propName)
    {
        if (obj.TryGetProperty(propName, out JsonElement val))
        {
            if (val.ValueKind == JsonValueKind.Number && val.TryGetInt64(out long l)) return l;
            if (val.ValueKind == JsonValueKind.Number && val.TryGetDouble(out double d)) return (long)Math.Round(d);
        }
        return 0;
    }

    private static string FormatCodeSizeCompact(long bytes)
    {
        if (bytes >= 1024L * 1024L * 1024L)
        {
            return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} GB";
        }
        if (bytes >= 1024L * 1024L)
        {
            return $"{bytes / (1024.0 * 1024.0):0.0} MB";
        }
        if (bytes >= 1024L)
        {
            return $"{bytes / 1024.0:0} KB";
        }
        return $"{bytes} B";
    }

    private static double TryGetJsonDouble(JsonElement obj, string propName)
    {
        if (obj.TryGetProperty(propName, out JsonElement val) && val.ValueKind == JsonValueKind.Number && val.TryGetDouble(out double d))
        {
            return d;
        }
        return 0.0;
    }

    public static string BuildDecompPrompt(
        GameCanvasSnapshot snapshot,
        string hubRoot,
        ToolchainManagerService toolchain,
        string? userLlmNotes = null,
        bool downloadToolsAsNeeded = true)
    {
        string kilnRoot = ResolveKilnRoot(hubRoot, toolchain);
        string kilnExe = ResolveKilnExePath(kilnRoot);
        string platformId = (snapshot.PlatformId ?? "").Trim().ToLowerInvariant();
        string platformLabel = FormatPlatformLabel(platformId);
        string title = string.IsNullOrWhiteSpace(snapshot.Title) ? "Selected Game" : snapshot.Title.Trim();

        string semanticDir = !string.IsNullOrWhiteSpace(snapshot.SemanticDir)
            ? snapshot.SemanticDir
            : Path.Combine(kilnRoot, "semantic", title);
        string mediaPath = !string.IsNullOrWhiteSpace(snapshot.RomFilePath)
            ? snapshot.RomFilePath
            : (!string.IsNullOrWhiteSpace(snapshot.PcInstallDir)
                ? snapshot.PcInstallDir
                : "(not linked yet — inspect Workspace / roms/ or ask user only if missing)");
        string decompDir = !string.IsNullOrWhiteSpace(snapshot.DecompDir)
            ? snapshot.DecompDir
            : Path.Combine(semanticDir, "decomp");
        string recompDir = Path.Combine(semanticDir, "recomp");
        string exportDir = ResolveExportDir(kilnRoot, semanticDir, title);

        string scriptsDir = Path.Combine(kilnRoot, "toolchain", "bundled", "golem-semantic-scripts");
        string verifyScript = Path.Combine(scriptsDir, "semantic_verify.py");
        string initHeadersScript = Path.Combine(scriptsDir, "init_clean_headers.py");
        string guestLayoutScript = Path.Combine(scriptsDir, "guest_layout_gen.py");
        string bridgeGenScript = Path.Combine(scriptsDir, "semantic_bridge_gen.py");
        string engineSuiteDir = Path.Combine(kilnRoot, "toolchain", "bundled", "engine-quarantine-suite");
        string quarantineScript = Path.Combine(engineSuiteDir, "engine_quarantine.py");
        string classRebuilderScript = Path.Combine(engineSuiteDir, "cpp_class_rebuilder.py");
        string ppcFnpackScript = Path.Combine(engineSuiteDir, "ppc_fnpack.py");
        string pspInspectorScript = Path.Combine(kilnRoot, "toolchain", "bundled", "psp-intake", "psp_umd_inspector.py");
        string psvitaInspectorScript = Path.Combine(kilnRoot, "toolchain", "bundled", "psvita-intake", "psvita_pkg_inspector.py");
        string wiiuInspectorScript = Path.Combine(kilnRoot, "toolchain", "bundled", "wiiu-intake", "wiiu_rpx_inspector.py");

        DecompTelemetrySnapshot? telemetry = TryReadDecompTelemetry(decompDir);
        bool isResuming = telemetry?.IsResuming == true;
        bool isPsp = string.Equals(platformId, PlatformIds.Psp, StringComparison.OrdinalIgnoreCase);
        bool isPsVita = string.Equals(platformId, PlatformIds.PsVita, StringComparison.OrdinalIgnoreCase);
        bool isWiiU = string.Equals(platformId, PlatformIds.WiiU, StringComparison.OrdinalIgnoreCase);
        long studioBytes = telemetry?.StudioCodeBytes > 0 ? telemetry.StudioCodeBytes : snapshot.TotalCodeBytes;
        long quarantinedBytes = telemetry is { HasSummaryJson: true }
            ? (telemetry.EngineQuarantinedCodeBytes + telemetry.SdkCodeBytes)
            : (snapshot.Appraisal?.SdkCodeBytes ?? 0);
        long fullBinaryBytes = studioBytes > 0 && quarantinedBytes > 0 ? studioBytes + quarantinedBytes : 0;
        bool hasLargeQuarantine = fullBinaryBytes > studioBytes
            && (quarantinedBytes >= studioBytes || quarantinedBytes >= 1024L * 1024L);
        bool isEngineQuarantinedMode = isWiiU || telemetry?.HasEngineQuarantine == true || hasLargeQuarantine;
        string elfSuffix = !string.IsNullOrWhiteSpace(telemetry?.ElfName) ? $", {telemetry.ElfName}" : "";

        var sb = new StringBuilder();
        if (isResuming)
        {
            sb.AppendLine($"# Resume Autonomous No-Cheat Semantic Decompilation — {title} ({platformLabel}{elfSuffix})");
            sb.AppendLine();
            sb.AppendLine($"Resume autonomously from the verified baseline below and complete **Stages 0–5 clean C99 semantic decompilation** strictly inside `{decompDir}` (including Stage 5 clean-room sanitized export and GDDS knowledge harvest). Do **not** start PC port wiring in this pass unless explicitly requested later.");
        }
        else
        {
            sb.AppendLine($"# Autonomous No-Cheat Semantic Decompilation Mission — {title} ({platformLabel}{elfSuffix})");
            sb.AppendLine();
            sb.AppendLine("Carry this project autonomously from its current state through a complete, verified, zero-cheat **Stages 0–5 clean C99 semantic decompilation** strictly inside `semantic/<Game>/` (including Stage 5 clean-room sanitized export and GDDS knowledge harvest). Do **not** start PC port wiring in this pass unless explicitly requested later.");
        }
        sb.AppendLine();

        sb.AppendLine("## Workspace & Current Snapshot");
        sb.AppendLine($"- **Game:** `{title}`");
        sb.AppendLine($"- **Platform:** `{platformLabel}` (`{platformId}`)");
        sb.AppendLine($"- **Kiln Root:** `{kilnRoot}`");
        sb.AppendLine($"- **Agent Entrypoint:** `{Path.Combine(kilnRoot, "FOR_AGENTS.md")}`");
        sb.AppendLine($"- **Workflow Rules:** `{Path.Combine(kilnRoot, "agent_docs", "SEMANTIC_WORKFLOW.md")}`");
        sb.AppendLine($"- **Live State JSON:** `{Path.Combine(kilnRoot, "golem_context.json")}`");
        sb.AppendLine($"- **Retail Media / Source (READ-ONLY):** `{mediaPath}`");
        sb.AppendLine($"- **Semantic Dir:** `{semanticDir}` (Decomp repo: `{decompDir}` | Truth Oracle: `{recompDir}` — strictly read-only)");
        sb.AppendLine($"- **Reference Library (READ-ONLY VANILLA):** `{Path.Combine(kilnRoot, "reference_library")}` (check `reference_library[]` in `golem_context.json` for vanilla upstream decomps to accelerate SDK/struct/symbol recovery — never modify them)");
        sb.AppendLine($"- **Verifier Script:** `{verifyScript}`");
        if (!string.IsNullOrWhiteSpace(telemetry?.VerifyIncrementalPath))
        {
            sb.AppendLine($"- **Incremental Verify Script:** `{telemetry.VerifyIncrementalPath}`");
        }
        sb.AppendLine($"- **Current Decomp Progress:** {DescribeCurrentDecompState(snapshot)}");
        if (hasLargeQuarantine)
        {
            long studioFnsCount = telemetry?.GameTotalFns > 0
                ? telemetry.GameTotalFns
                : (snapshot.Appraisal?.GameFunctions ?? 0);
            string fnsLabel = studioFnsCount > 0 ? $"~{studioFnsCount:N0} studio gameplay fns — " : "";
            sb.AppendLine($"- **Studio Decomp Scope (Black Box Code):** **`{FormatCodeSizeCompact(studioBytes)} / {FormatCodeSizeCompact(fullBinaryBytes)}`** ({fnsLabel}{FormatCodeSizeCompact(quarantinedBytes)} of stock engine / middleware / SDK code is quarantined; **lift ONLY the studio gameplay slice**, never rewrite stock UE3/PhysX/Scaleform/Wwise/Bink/SDK code)");
        }
        if (telemetry?.HasSummaryJson == true)
        {
            var fnParts = new List<string>
            {
                $"semantic={telemetry.SemanticFns}/{telemetry.TotalFns} fns ({telemetry.CompleteCodePct.ToString("0.00", CultureInfo.InvariantCulture)}%)"
            };
            if (telemetry.GameTotalFns > 0)
            {
                int remaining = Math.Max(0, telemetry.GameTotalFns - telemetry.GameMatchedFns);
                fnParts.Add($"game={telemetry.GameMatchedFns}/{telemetry.GameTotalFns} ({remaining} remaining)");
            }
            fnParts.Add($"named={telemetry.NamedFns}/{telemetry.TotalFns}");
            if (telemetry.EngineQuarantinedFns > 0)
            {
                fnParts.Add($"engine_quarantined={telemetry.EngineQuarantinedFns}");
            }
            if (telemetry.SdkQuarantinedFns > 0)
            {
                fnParts.Add($"sdk_quarantined={telemetry.SdkQuarantinedFns}");
            }
            sb.AppendLine("- **Verified Live Baseline (`docs/progress/summary.json`):**");
            sb.AppendLine($"  - `{string.Join(" | ", fnParts)}`");
            sb.AppendLine($"  - `clang_files={telemetry.ClangCleanFiles}/{telemetry.ClangTotalFiles}` (`-std=gnu99 -O2 -Wall -Wextra -Werror`) | `lint={telemetry.LintFindings}` | `ptr_cast={telemetry.PtrCastHelpers}` | `oversized={telemetry.OversizedFiles}` | `unresolved_externs={telemetry.UnresolvedExterns}` | `nul_corrupt={telemetry.NulCorruptFiles}`");
            sb.AppendLine($"  - `oracle_overrides={telemetry.OracleVerifiedFns}` (`shadow_fns={telemetry.OracleShadowFns}`, `trace_only={telemetry.OracleTraceOnlyFns}`) | `shadow_calls={telemetry.OracleShadowCalls}` | `shadow_mismatches={telemetry.OracleShadowMismatches}` | `polish={telemetry.PolishGatesPassed}/{telemetry.PolishGatesTotal}`");
        }
        sb.AppendLine();

        sb.AppendLine("## Live Kiln Toolkit Appraisal Snapshot");
        sb.AppendLine("This is what Kiln currently sees in `toolchain/`. Verify these tools against the actual target binary in **Phase 0** before declaring safe unattended execution:");
        AppendToolkitTable(sb, toolchain, kilnRoot, platformId, downloadToolsAsNeeded);
        sb.AppendLine();
        sb.AppendLine($"- **Platform Pipeline Note ({platformLabel}):** {GetPlatformPipelineHint(platformId)}");
        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(userLlmNotes))
        {
            sb.AppendLine("## User Notes & Preferences");
            sb.AppendLine(userLlmNotes.Trim());
            sb.AppendLine();
        }

        AppendPhase0ToolkitBlock(
            sb,
            kilnRoot,
            platformId,
            platformLabel,
            title,
            "Read `FOR_AGENTS.md`, `AGENTS.md`, `golem_context.json`, and `agent_docs/SEMANTIC_WORKFLOW.md`.",
            "Inspect the retail media / executable (`intake` or read-only `roms/`), check the platform toolchain scope above, and confirm you have every disassembler, static recompiler/lifter, Clang/LLVM toolchain, Python script (`semantic_verify.py`), and extractor needed to go from current state -> Stage 5.",
            $"\"Safe to walk away — I've verified Kiln's toolkit has everything needed for {title} ({platformLabel}). I will keep working autonomously until all 6 decomp stages (Stages 0–5: 100% Decomp Ready) pass strict no-cheat verification and sanitized export.\"",
            downloadToolsAsNeeded);

        if (isResuming)
        {
            int remainingFns = telemetry!.GameTotalFns > 0
                ? Math.Max(0, telemetry.GameTotalFns - telemetry.GameMatchedFns)
                : Math.Max(0, telemetry.TotalFns - telemetry.SemanticFns);
            sb.AppendLine("## Immediate Step 1 — Resume Audit & Continuity");
            sb.AppendLine("1. **Audit Partial Drafts First:** Before launching new lifting waves, inspect `src/game/`, `include/`, and any in-progress wave manifests/scratch queues for unintegrated or partially lifted `.c`/`.h` files, audit exact coverage & clean C99 quality, and finish integrating them cleanly.");
            sb.AppendLine("2. **Preserve Verified Metadata & Symbols:** Preserve already-assigned symbols, structs, and signatures in `config/symbol_addrs.txt`, `config/semantic_overrides.json`, and shared headers (`include/game_protos.h`, `include/types/`, `include/globals.h`).");
            sb.AppendLine($"3. **Skip Redundant Re-Bootstrap:** Do not regenerate already-verified Stage 0/1 artifacts unless a verifier gate fails; proceed directly into lifting and verifying the remaining `{remainingFns}` unlifted functions.");
            sb.AppendLine();
        }

        sb.AppendLine("## Non-Negotiable No-Cheating Semantic Decompilation Law");
        sb.AppendLine("No byte-for-byte instruction matching is required — optimize for genuinely human-readable, idiomatic, typed C99 grounded 1-to-1 in the binary's real symbols and structs. Cheating lint gates or faking 100% scores is strictly forbidden:");
        sb.AppendLine("1. **Two-Phase Bulk Pipeline (Never Blind Single-Sweep):**");
        sb.AppendLine($"   - **Phase 1 — Struct & Symbol Skeleton:** First scaffold clean-room hardware/SDK headers via `python \"{initHeadersScript}\" --platform {platformId} --repo \"{decompDir}\"` (place SDK/HW declarations under `include/sdk/` + `include/hw/`, never `src/sce/`/`src/libultra/`/`src/psyq/` so clean exports compile 100% standalone). Scan clusters by overlay, shared globals, or call graph *first* to build ONE canonical set of shared typed structs in `decomp/include/types/` (zero duplicated per-file/per-wave `*W7*`..`*W15*` partial structs — enforced by `wave-struct-dup`), name globals/tables in `decomp/config/symbol_addrs.txt`, and generate/audit 32-bit guest layout headers (`*_layouts.h`) via `python \"{guestLayoutScript}\" --audit \"{decompDir}\"` (`_Static_assert` offsets + `u32` `*GuestPtr32` pointers).");
        sb.AppendLine("   - **Phase 2 — Bottom-Up Function Decoding:** Lift callers bottom-up (small leaf functions first) in **5–10 function batches with fresh context per batch** into pre-sorted subsystem modules (`decomp/src/game/<subsystem>/<topic>.c`, plain-English 1–2 line header comments, no `*_band_XX_wY` / `*_w10_*` leaks, no foreign `kf4` templates).");
        sb.AppendLine("2. **Banned Patterns (Hard Fail):**");
        sb.AppendLine("   - **Zero pointer-offset box wrappers:** never write `*_Ref*()->val`, `*_Ptr*()`, `READ_U32(ptr + 0x14)`, `OffsetAddr`, or `(uintptr_t)ptr + offset` arithmetic. Use real typed `struct->field` access.");
        sb.AppendLine("   - **Zero disguised register/placeholder names:** never use `p_arg_\\d+`, `arg\\d+`, `param_\\d+`, `uVar\\d+`, `tmp_*`, `temp_*`, `loc_*`, `stk_*`, `var_*`, `phi_*`, or unresolved `unk_*` identifiers in `.c`.");
        sb.AppendLine("   - **Zero goto-emulation wrappers:** never use `flow_block`, `flow_jump`, or `while (1) { switch (state) ... }` around raw assembly jumps. Write native C `if/else`, `for`, and `while`.");
        sb.AppendLine("   - **Zero raw memory/MMIO hex literals in `.c`:** name RDRAM/EE symbols in `config/symbol_addrs.txt` and put hardware MMIO registers in headers as typed `#define` macros.");
        sb.AppendLine("   - **Zero hex symbol names in code or comments:** never leave `D_XXXXXXXX`, `func_XXXXXXXX`, or `jtbl_XXXXXXXX` in `.c`/`.h` source or comments.");
        sb.AppendLine("   - **Zero bulk mechanical `m2c` AST-lifting bypasses:** never write a Python script to auto-convert hundreds of `m2c` functions in one sweep; never emit `local_slot_XX`/`frame_sp` scalars, mass `(void)` dead-store suppressions, `*_view_*`/`*_w32`/`*_varw`/`*_as_vt`/`*_stack_addr` wrappers, `saved_val_2`/`acc_val_3`/`f_tmp_2` register chains, pattern function names (`*_Proc_N`, `*_StepMethod_N`, `*_EvalFloat_N`, `*_VtableN_SlotN`), or offset-placeholder struct fields (`field_XXXX`/`fval_XXXX`/`ptr_XXXX`) — decode real stack structs (`Vec4f`/`Mat44`) and real domain names per 5–10 function batch.");
        sb.AppendLine("3. **Oracle-Grounded Symbol Resolution (Zero Phantom `extern`s):**");
        sb.AppendLine("   - **Never invent local `extern` aliases** just to silence Clang. Trace every unknown callee/global against `asm/`, read-only `recomp/src/*.cpp`, and `config/symbol_addrs.txt` (including MIPS `$gp` offsets and `lui`/`addiu` effective addresses).");
        sb.AppendLine("   - Declare shared globals once at the root of each `#include` chain, and unify cross-subsystem prototypes using `void *` in shared headers instead of pointer casts in `.c` (`ptr_cast = 0`).");
        sb.AppendLine("4. **Honesty Over Fake 100% Scores & Evidence-Backed Constant Naming:**");
        sb.AppendLine("   - If a struct field's purpose is still uncertain, declare an honest typed slot with a `TODO` comment in the header and report `\"Partial\"` in `summary.json` rather than hiding unknowns.");
        sb.AppendLine("   - Trace writers and callers before naming magic constants (`0xDU`, `0xFFU`, bitmasks). Name universal sentinels (`*_NONE`/`*_INVALID`) and proven roles using `#define`/`enum`; never guess unproven names (leave an honest neutral constant or factual comment).");
        sb.AppendLine("5. **Parallel Wave Isolation & Central Integration Protocol:**");
        sb.AppendLine("   - When parallelizing waves across subagents, enforce **strict file isolation**: each worker writes **ONLY** its own new `.h`/`.c` files + a per-worker manifest JSON, and NEVER edits shared `config/symbol_addrs.txt`, `config/functions_catalog.json`, `config/semantic_overrides.json`, `include/game_protos.h`, `include/types/all_types.h`, `include/globals.h`, `src/game/core/globals_*.c`, or `build/stage4_oracle_adapters.c`.");
        sb.AppendLine("   - Integrate centrally in the coordinator after auditing `0` missing/extra addresses and `0` symbol/typedef collisions. Route new global definitions strictly into canonical globals translation units (`src/game/core/globals_*.c` or equivalent), and prune newly-lifted functions from pending stubs in `build/stage4_oracle_adapters.c` without duplicating `ora_*` helpers or `RecompCtx` typedefs.");
        sb.AppendLine("6. **SDK Header Hygiene (Bridge Safety):**");
        sb.AppendLine("   - Never `#include` K&R non-prototype SDK shim headers inside public `.h` files pulled into `semantic_bridge.h` / `stage4_oracle_adapters.c`.");
        if (string.Equals(platformId, PlatformIds.Ps2, StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine("   - **NO `sdk/ee_sdk.h` IN HEADERS:** Never `#include \"sdk/ee_sdk.h\"` in any `.h` file (K&R `()` declarations break `semantic_bridge.h` / `stage4_oracle_adapters.c` under `-Werror`). Include `\"sdk/ee_sdk.h\"` ONLY inside `.c` files wrapped in `#if defined(__clang__)` / `#pragma clang diagnostic push` / `#pragma clang diagnostic ignored \"-Wdeprecated-non-prototype\"` / `#endif ... #pragma clang diagnostic pop`.");
        }
        if (platformId is PlatformIds.Ps2 or PlatformIds.N64 or PlatformIds.Ps1 or PlatformIds.Psp or PlatformIds.PsVita or PlatformIds.WiiU)
        {
            sb.AppendLine("7. **64-Bit Host vs. 32-Bit Guest Shadow Law:**");
            sb.AppendLine("   - Mark pure scalar functions `\"shadow_pure\"` and flat pointer-free-struct void/scalar functions `\"shadow_struct\"` (never pad eligible pure/flat-struct functions as `\"trace_only\"`).");
            sb.AppendLine("   - Mark ALL pointer-returning, pointer/vtable-bearing-struct, nested-pointer-deref, and variadic functions `\"trace_only\"`, and **omit `\"...\"`** from `args[]` in `semantic_overrides.json`.");
            if (isWiiU)
            {
                sb.AppendLine("   - **Wii U Big-Endian Espresso PPC:** Wii U guest memory is 32-bit **big-endian** PowerPC running on a 64-bit little-endian host — always use `_Static_assert`-checked `*_wiiu_layouts.h` offsets and compare against the oracle via `semantic_bridge_gen.py --platform wiiu` / live `DT_HOOK` shadow hooks.");
            }
        }
        if (isEngineQuarantinedMode)
        {
            string scopeRatioText = hasLargeQuarantine
                ? $"`{FormatCodeSizeCompact(studioBytes)} / {FormatCodeSizeCompact(fullBinaryBytes)}`"
                : "the studio gameplay slice";
            int qItemNum = (platformId is PlatformIds.Ps2 or PlatformIds.N64 or PlatformIds.Ps1 or PlatformIds.Psp or PlatformIds.PsVita or PlatformIds.WiiU) ? 8 : 7;
            sb.AppendLine($"{qItemNum}. **3-Tier Engine & Middleware Quarantine Law:**");
            sb.AppendLine($"   - Never waste effort decompiling stock engine (`UE3`/`UE4` `U*`/`A*`/`F*`/`T*`) or third-party middleware (`PhysX`, `Scaleform GFx`, `Wwise`, `Bink`, `Havok`, `CRIWARE`, `STL`/console SDK). Classify and quarantine them via `engine_quarantine.py` (`engine_quarantined`, `middleware_quarantined`, `sdk_quarantined`, `crt_quarantined`), let the read-only Truth Oracle (`recomp/src/`) keep executing them untouched, and spend 100% of clean C99 authoring strictly on {scopeRatioText}.");
        }
        sb.AppendLine();

        sb.AppendLine("## Stages 0–5 Execution & Mandatory Verification Gates");
        if (isEngineQuarantinedMode)
        {
            string scopeDesc = hasLargeQuarantine
                ? $" (`{FormatCodeSizeCompact(studioBytes)} / {FormatCodeSizeCompact(fullBinaryBytes)}`)"
                : "";
            string stage0ToolNote = isWiiU
                ? $" Use `python \"{wiiuInspectorScript}\"` to inspect the `.rpx`/`.wua` and export Green Hills symbols,"
                : isPsp
                    ? $" Use `python \"{pspInspectorScript}\"` to inspect the `.cso`/`.iso` (and `--decompress-iso` when a recompiler needs raw `.iso`),"
                    : isPsVita
                        ? $" Use `python \"{psvitaInspectorScript}\"` to inspect the `.zip`/`.vpk` package, DLC, NoNpDrm status, and `eboot.bin`/`.suprx` modules,"
                        : "";
            sb.AppendLine($"1. **Stage 0 — Intake & Truth Oracle:** Extract/identify sections cleanly (retail media strictly read-only).{stage0ToolNote} and build/verify the untouched Truth Oracle baseline (`recomp/src/`).");
            sb.AppendLine($"2. **Stage 1 — Symbols & 3-Tier Engine/SDK Quarantine:** Run `python \"{quarantineScript}\" --repo \"{decompDir}\"` to separate Studio Game Code from stock Engine, Middleware, and SDK/CRT (`config/quarantine_manifest.json` + `docs/subsystem_breakdown.md`), shrinking the target to the true studio gameplay slice{scopeDesc}.");
            sb.AppendLine($"3. **Stage 2 — Class Map, Types & Structs:** Run `python \"{classRebuilderScript}\" --repo \"{decompDir}\" --only-studio --emit-docs` to build the leaf-first C++ class roadmap (`docs/class_map.json`, `docs/studio_classes.md`), then run `python \"{initHeadersScript}\" --platform {platformId} --repo \"{decompDir}\"` + `python \"{guestLayoutScript}\" --audit \"{decompDir}\"` to complete the Phase 1 shared typed skeleton in `decomp/include/types/` (with 32-bit `*_layouts.h`) and `config/symbol_addrs.txt`.");
            if (isWiiU)
            {
                sb.AppendLine($"4. **Stage 3 — Clean Studio C99 (Leaf-First PPC Bundles):** Lift studio classes bottom-up in 5–10 function batches. Extract focused per-class PowerPC oracle bundles + `DT_HOOK` stubs via `python \"{ppcFnpackScript}\" --repo \"{decompDir}\" --class <ClassName> --limit 8` (never dump raw multi-hundred-MB `recomp/src/` into context). Compile all game units with `-std=gnu99 -O2 -Wall -Wextra -Werror` and run `python \"{verifyScript}\" --platform {platformId} --repo \"{decompDir}\" --strict` + `python \"{guestLayoutScript}\" --audit \"{decompDir}\"` after **every** batch.");
            }
            else
            {
                sb.AppendLine($"4. **Stage 3 — Clean Studio C99 (Studio Slice Only):** Lift studio gameplay modules bottom-up in 5–10 function batches (never lifting quarantined engine/middleware). Compile all game units with `-std=gnu99 -O2 -Wall -Wextra -Werror` and run `python \"{verifyScript}\" --platform {platformId} --repo \"{decompDir}\" --strict` + `python \"{guestLayoutScript}\" --audit \"{decompDir}\"` after **every** batch.");
            }
        }
        else
        {
            sb.AppendLine("1. **Stage 0 — Intake & Truth Oracle:** Extract/identify sections cleanly (retail media strictly read-only) and build/verify the untouched Truth Oracle baseline (`recomp/src/`).");
            sb.AppendLine("2. **Stage 1 — Symbols & SDK Quarantine:** Recover `config/symbol_addrs.txt` and quarantine standard vendor SDK/CRT routines.");
            sb.AppendLine($"3. **Stage 2 — Types, Structs & Globals:** Run `python \"{initHeadersScript}\" --platform {platformId} --repo \"{decompDir}\"` + `python \"{guestLayoutScript}\" --audit \"{decompDir}\"` to complete the Phase 1 shared typed skeleton in `decomp/include/types/` (with 32-bit `*_layouts.h`) and `config/symbol_addrs.txt`.");
            sb.AppendLine($"4. **Stage 3 — Clean Studio C99:** Lift gameplay modules bottom-up in 5–10 function batches (or isolated parallel waves with central integration). Compile all game units with `-std=gnu99 -O2 -Wall -Wextra -Werror` and run `python \"{verifyScript}\" --repo \"{decompDir}\" --strict` + `python \"{guestLayoutScript}\" --audit \"{decompDir}\"` after **every** wave/batch.");
        }
        if (!string.IsNullOrWhiteSpace(telemetry?.VerifyIncrementalPath))
        {
            sb.AppendLine($"5. **Stage 4 — Oracle Verify & Incremental Wave Gate:** Keep `recomp/` strictly read-only, register studio overrides and populate `\"headers\"` in `semantic_overrides.json`, regenerate `semantic_bridge.h`/`semantic_bridge.c` + shadow harness via `python \"{bridgeGenScript}\" --platform {platformId} --manifest \"{Path.Combine(decompDir, "config", "semantic_overrides.json")}\" --emit-harness`{(isWiiU ? " (and/or live `DT_HOOK` runtime shadow verification if a static-recomp PC port is staged)" : "")}, compile/run with `-DVERIFY_SEMANTIC=1 -DSEMANTIC_BRIDGE_INCLUDE_HEADERS=1` (zero `-include` workarounds; `build/semantic_verify_report.json` with genuine runtime `shadow_fns > 0`, `shadow_calls > 0`, `0` mismatches), and pass `--strict --require-shadow`. **After every wave**, run `powershell -ExecutionPolicy Bypass -File \"{telemetry.VerifyIncrementalPath}\"` and require `ALL_VERIFY_PASS` (`lint=0`, `ptr_cast=0`, `wave_structs=0`, `shadow_mismatches=0`, `Kiln.exe --status-json` exit `0`) before starting the next wave.");
        }
        else
        {
            sb.AppendLine($"5. **Stage 4 — Oracle Verify & Incremental Wave Gate:** Keep `recomp/` strictly read-only, register studio overrides and populate `\"headers\"` in `semantic_overrides.json`, emit self-contained `semantic_bridge.h`/`semantic_bridge.c` + shadow harness (`python \"{bridgeGenScript}\" --platform {platformId} --manifest \"{Path.Combine(decompDir, "config", "semantic_overrides.json")}\" --emit-harness`{(isWiiU ? " and/or live `DT_HOOK` runtime shadow verification if a static-recomp PC port is staged" : "")}), compile and execute the shadow runner with `-std=gnu99 -O2 -Wall -Wextra -Werror -DVERIFY_SEMANTIC=1 -DSEMANTIC_BRIDGE_INCLUDE_HEADERS=1` (zero `-include` workarounds; `build/semantic_verify_report.json` with genuine runtime `shadow_fns > 0`, `shadow_calls > 0`, `0` mismatches), and pass `--strict --require-shadow`. Once Stage 4 begins, scaffold `decomp/build/verify_incremental.ps1` so every wave runs incremental Clang compilation, bridge regeneration, shadow execution, `semantic_verify.py --strict`, `guest_layout_gen.py --audit`, and `\"{kilnExe}\" --status-json` (`ALL_VERIFY_PASS`) before starting the next wave.");
        }
        sb.AppendLine("6. **Stage 5 — Decomp Ready & Sanitized Export:**");
        sb.AppendLine($"   1. Run `python \"{verifyScript}\" --repo \"{decompDir}\" --strict --require-polish --require-shadow` and verify **100% (`5/5` polish gates, `shadow_calls > 0`, `shadow_mismatches == 0`, `lint=0`, `0` unresolved externs, `nul_corrupt_files = 0` via `[NUL-CORRUPT]` guard, `100%` Clang)** — never delete or ignore NUL-corrupted files; recover or re-author cleanly.");
        sb.AppendLine($"   2. Export clean-room tree via `\"{kilnExe}\" --export-decomp \"{title}\"`.");
        sb.AppendLine($"   3. Re-run `python \"{verifyScript}\" --repo \"{exportDir}\" --strict --require-polish` post-export and confirm `5/5` pass.");
        sb.AppendLine($"   4. Update `decomp/docs/progress/summary.json`, run `\"{kilnExe}\" --status-json`, and log newly proven findings into `{Path.Combine(kilnRoot, "agent_docs", "extras")}` (`codex/<platform>/` or platform playbook) + its `000` index + `agent_docs/GDDS.md`.");
        sb.AppendLine();

        sb.AppendLine("## Autonomy & Telemetry Rules");
        sb.AppendLine("- **Never** pause between waves, batches, or stages once Phase 0 passes.");
        sb.AppendLine("- **GDDS Knowledge Harvest (Post-Decompilation):** Before delivering the final report, log any newly proven, reusable decompilation findings (compiler/ABI quirks, SDK/overlay traps, recompiler fallthrough/multi-entry fixes, or studio engine architecture) into the matching GDDS shelf under `agent_docs/extras/codex/<platform>/` (or `agent_docs/extras/` for PS2) and update its `000` index + `agent_docs/GDDS.md`. Record only directly verified facts (never fabricate offsets/signatures and never write into read-only `reference_library/`).");
        sb.AppendLine($"- **Keep Kiln live:** Update `decomp/docs/progress/summary.json` honestly and run `\"{kilnExe}\" --status-json` after every wave and major milestone.");
        sb.AppendLine("- **Final Report:** Only conclude after Stage 5 passes `--strict --require-polish` both before and after `--export-decomp`. Summarize Stage 0–5 metrics, `semantic_verify.py` gate results (including honest `game=` vs. `semantic=` function counts, `shadow_fns` vs. `trace_only` override split, `shadow_calls`/`shadow_mismatches`, and `nul_corrupt_files=0`), harvested GDDS entries (if any), and the export path.");

        return sb.ToString();
    }

    public static string BuildPcPortPrompt(
        GameCanvasSnapshot snapshot,
        string hubRoot,
        ToolchainManagerService toolchain,
        string? userLlmNotes = null,
        bool downloadToolsAsNeeded = true)
    {
        string kilnRoot = ResolveKilnRoot(hubRoot, toolchain);
        string kilnExe = ResolveKilnExePath(kilnRoot);
        string platformId = (snapshot.PlatformId ?? "").Trim().ToLowerInvariant();
        string platformLabel = FormatPlatformLabel(platformId);
        string title = string.IsNullOrWhiteSpace(snapshot.Title) ? "Selected Game" : snapshot.Title.Trim();

        string semanticDir = !string.IsNullOrWhiteSpace(snapshot.SemanticDir)
            ? snapshot.SemanticDir
            : Path.Combine(kilnRoot, "semantic", title);
        string pcPortDir = !string.IsNullOrWhiteSpace(snapshot.PcPortDir)
            ? snapshot.PcPortDir
            : Path.Combine(kilnRoot, "pc port", title);
        string mediaPath = !string.IsNullOrWhiteSpace(snapshot.RomFilePath)
            ? snapshot.RomFilePath
            : (!string.IsNullOrWhiteSpace(snapshot.PcInstallDir)
                ? snapshot.PcInstallDir
                : "(not linked yet — inspect Workspace / roms/ or ask user only if missing)");

        var sb = new StringBuilder();
        sb.AppendLine($"# Autonomous Native Windows PC Port & 30-Second Live Smoke-Test Mission — {title} ({platformLabel})");
        sb.AppendLine();
        sb.AppendLine("Build, wire, and thoroughly runtime-verify a standalone **native Windows PC port** inside `pc port/<Game>/`. You must **never** hand off a \"complete\" notice after a mere compile or static capability check — you are required to launch the built `.exe` live for its **first 30 seconds**, inspect visual/audio/pacing/input behavior for anything \"off\", and automatically fix every defect before declaring completion.");
        sb.AppendLine();

        sb.AppendLine("## Workspace & Current Snapshot");
        sb.AppendLine($"- **Game:** `{title}`");
        sb.AppendLine($"- **Platform:** `{platformLabel}` (`{platformId}`)");
        sb.AppendLine($"- **Kiln Root:** `{kilnRoot}`");
        sb.AppendLine($"- **Agent Entrypoint:** `{Path.Combine(kilnRoot, "FOR_AGENTS.md")}`");
        sb.AppendLine($"- **Workflow Rules:** `{Path.Combine(kilnRoot, "agent_docs", "PC_PORT_WORKFLOW.md")}`");
        sb.AppendLine($"- **Live State JSON:** `{Path.Combine(kilnRoot, "golem_context.json")}`");
        sb.AppendLine($"- **Retail Media / Source (READ-ONLY):** `{mediaPath}`");
        sb.AppendLine($"- **Semantic Decomp Dir:** `{semanticDir}` (Truth Oracle `{Path.Combine(semanticDir, "recomp")}` is strictly read-only)");
        sb.AppendLine($"- **PC Port Dir:** `{pcPortDir}`");
        sb.AppendLine($"- **Reference Library (READ-ONLY VANILLA):** `{Path.Combine(kilnRoot, "reference_library")}` (check `reference_library[]` in `golem_context.json` for vanilla upstream PC ports/renderers — never modify them)");
        sb.AppendLine($"- **Current Progress:** Decomp {DescribeCurrentDecompState(snapshot)} | PC Port {DescribeCurrentPortState(snapshot)}");
        sb.AppendLine();

        sb.AppendLine("## Live Kiln Toolkit Appraisal Snapshot");
        sb.AppendLine("This is what Kiln currently sees in `toolchain/`. Verify these compilers, runtime libraries, and graphics backends in **Phase 0**:");
        AppendToolkitTable(sb, toolchain, kilnRoot, platformId, downloadToolsAsNeeded);
        sb.AppendLine();
        sb.AppendLine($"- **Platform Pipeline Note ({platformLabel}):** {GetPlatformPipelineHint(platformId)}");
        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(userLlmNotes))
        {
            sb.AppendLine("## User Notes & Preferences");
            sb.AppendLine(userLlmNotes.Trim());
            sb.AppendLine();
        }

        AppendPhase0ToolkitBlock(
            sb,
            kilnRoot,
            platformId,
            platformLabel,
            title,
            "Read `FOR_AGENTS.md`, `AGENTS.md`, `golem_context.json`, and `agent_docs/PC_PORT_WORKFLOW.md`.",
            "Inspect `semantic/<Game>/` (prefer clean C99 decomp + oracle bridge when ready), existing `pc port/` reference implementations, and the retail media/install path.",
            $"\"Safe to walk away — I've verified Kiln's toolkit has everything needed for {title} ({platformLabel})'s PC port. I will build every capability and run automated 30-second live smoke-test & auto-fix loops until the running executable is verified clean.\"",
            downloadToolsAsNeeded);

        sb.AppendLine("## Phase 1 — Native Windows PC Port Build & Universal Standards (`agent_docs/PC_PORT_WORKFLOW.md`)");
        sb.AppendLine("Build cleanly inside `pc port/<Game>/` with zero retail media left inside `pc port/` or `releases/`:");
        sb.AppendLine("1. **Architecture, 64-Bit Host vs. 32-Bit RDRAM Safety & Template Reuse:** Every Kiln console PC port is compiled as a **64-bit (`x64`) Windows executable** running a **32-bit guest RDRAM** buffer (`sizeof(void *) == 8` vs `4` on console). **NEVER cast `rdram + guest_addr` to a decomp C struct containing native `T *` pointer fields** — every field after a pointer shifts by `+4`/`+8+` bytes on x64 and corrupts RDRAM! Always use explicit 32-bit byte offsets (`READ32`/`WRITE32`, `u32` guest pointers, or `*_ps2_layouts.h` / `_Static_assert`-checked 32-bit layout headers from `guest_layout_gen.py`). " + (string.Equals(platformId, PlatformIds.Ps2, StringComparison.OrdinalIgnoreCase) ? "For PS2 ports, sync/start from `toolchain/bundled/ps2-port-core/` via `tools/sync_ps2_port_core.ps1` (which includes `mpeg2_reset()` black init, synchronous DMAC snapshots, and `SCALE_FIELD_LINES`) without copying donor-game gameplay hacks." : "Reuse proven Kiln `pc port/` HAL/renderer/audio/overlay implementations for this console without copying donor-game gameplay mods or unused ray-tracing passes."));
        sb.AppendLine("2. **100% Universal Kiln Capabilities:** Wire all platform capabilities (`14/14` N64, `13/13` PS2, `9/9` PS1, or PC deploy/hook standard):");
        sb.AppendLine("   - **Default Borderless + Desktop Native:** Launch by default in **Borderless Windowed at Desktop Native Resolution** (`display_mode: \"borderless\"`, `render_width: 0`, `render_height: 0`, `vsync: true`, `frame_rate: \"native\"`), with live mid-game resolution & display-mode switching and VRR-safe swapchains (`VK_FULL_SCREEN_EXCLUSIVE_DISALLOWED_EXT`).");
        sb.AppendLine("   - **Mouse Menus & Intro Skips (Mandatory for ALL Games — `blueprints/universal-menu-mouse-ux.md`):** Point-and-click menus (`hover >= 1 px`, `LMB` confirm, `RMB` back, scroll wheel) active across all control styles, 1s idle auto-hiding retro pixel cursor (`bool g_has_activity` + padded square cursor, never `SDL_GetTicks() | 1u`), smart relative mouse capture/release, DPI-aware centered `4:3` hitbox projection, AND click/key-to-skip opening logos, intros, Press Start screens, and credits (`FeedIntroKey` scancode filter ignoring modifiers and `F1..F24`, `>= 6`-tick / `>= 200 ms` cooldown, zero accidental mid-level cutscene skips).");
        if (string.Equals(platformId, PlatformIds.N64, StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine("   - **N64 Controller Pak & Rumble Combo Pak (Mandatory for ALL N64 Games — `blueprints/n64-controller-rumble-pak.md`):** Report `ultramodern::input::Pak::ControllerAndRumblePak` on Port 1 and all connected pads in `get_connected_device_info`, initialize `SDL_INIT_HAPTIC` + `set_rumble` bursts gated by `rumble_enabled`, register persistent `userdata/memcard/controller_pak_p1.pak` via `recomp::register_config_path(...)`, and wire `osPfs*` + `osMotor*` libultra shims & Pattern A/B compatibility hooks.");
        }
        sb.AppendLine("   - **Controls & `Custom` Profile:** Provide a **`Custom`** interactive controller/keyboard rebinding profile in `F1 -> Controls` (persisted in `userdata/settings.json`), alongside console-faithful defaults and IME-safe `F1` overlay (`SDL_StartTextInput`/`SDL_StopTextInput`, viewport clamping, external windowed overlay when bordered windowed, `ALWAYS_ON_TOP`).");
        sb.AppendLine("   - **Saves, Fast-Forward & Bug Reports:** True `8 MB` folder memory card (`userdata/memcard/`), true `F5`/`F9` single-slot Quick Save/Load, true HAL-level `F8` Fast-Forward (`3.0x` default with audio), and `F12` Bug Report packager (`userdata/reports/golem_br-<game>-xxxxx.zip`, <= 2 MB JPEG + 24 kHz IMA ADPCM WAV + word-wrapped notes).");
        sb.AppendLine("   - **Single Unified Port + Tracked Siloed `mods/` (`A -> Z` Load Order):** Ship a single unified executable (`out/<Game>Port.exe`) with NO separate Pure Vanilla build (`<Game>Port_Vanilla.exe`) or `--vanilla` mode. Keep base port fixes (HAL, rendering, audio, `F1`-`F12`, Menu Mouse UX, bug fixes, faithful controls) in `port/` clean, and track all mods done to the port inside siloed `mods/<folder>/` directories (`mod.json` + optional `overrides/`), loaded strictly A -> Z (`Z_modname` loads last), registered in Kiln's **Mods** workspace, and exposed in `F1 -> Mods` (**Blueprints** on top, **Custom Mods** underneath, checkboxes + `Save & Reload Port` warning that F5/F9 save states do not transfer and players must save normally first).");
        sb.AppendLine("   - **Platform Safeguards:** Apply universal rules in `agent_docs/PC_PORT_WORKFLOW.md` plus platform playbooks: PS2 → `agent_docs/extras/PS2_DECOMP_AND_RENDERING_PLAYBOOK.md` §6 (`PATH 3` 3D widescreen guard, edge wrap-bleed clamp, progressive interlace half-offset & leaked `TEX1` UI guard, surface upload coalescing, movie audio FIFO & IOP heap disjointness); N64 → `agent_docs/extras/codex/n64/300_microcodes_and_porting/304_N64_RECOMP_RT64_MUSYX_SAFEGUARDS.md` (`N64ModernRuntime` + `RT64` Vulkan/SPIR-V, `RefreshRate::Original`, `OS_EVENT_AI` pacing + `musyx_dc_inval`, CPU portal culling/scissor hooks, `ControllerAndRumblePak`, retro pixel cursor).");
        sb.AppendLine();

        sb.AppendLine("## Phase 2 — Mandatory Automated \"First 30 Seconds\" Smoke-Test & Auto-Fix Loop");
        sb.AppendLine("**Do NOT mark the port complete just because CMake compiles or static wiring hits 100%.** You must run an automated live-runtime verification loop on the built executable in `pc port/<Game>/out/` (or deployed install for PC games) until a full 30-second run is spotless:");
        sb.AppendLine("1. **Automated 30-Second Launch & Capture Harness:**");
        sb.AppendLine("   - Launch the compiled `.exe` for **at least 30 real seconds** (boot -> studio/publisher logos -> intro/FMV/attract -> title screen -> send Start / A / Cross / Enter input into main menu or first playable scene + toggle `F1` overlay if supported).");
        sb.AppendLine("   - Capture timestamped screenshots across the 30-second window (e.g. `t = 2s, 5s, 10s, 15s, 22s, 30s` using an offscreen/window-capture or built-in frame dump hook), record audio device/PCM activity, and capture stdout/stderr/FPS/Vulkan logs.");
        sb.AppendLine("2. **Diagnose Everything \"Off\" (Zero Tolerance Audit):**");
        sb.AppendLine("   - **Stability & Boot:** Zero crashes, deadlocks, unhandled exceptions, Vulkan device-lost/validation errors, or stuck black screens (`> 5s`).");
        sb.AppendLine("   - **Visual Quality (inspect every captured screenshot):** Check for missing/corrupted geometry or textures, broken 2D HUD/fonts, 16:9 widescreen portal-culling holes or double-squeezed shadows/terrain, UV wrap-bleed seams, half-line interlace wiggle / `TEX1` filtering flicker, wrong aspect ratio, or clipped/misaligned overlays.");
        sb.AppendLine("   - **Frame Pacing & Timing:** Confirm steady target FPS/VI pacing with no unthrottled turbo menus, no GPU->RDRAM readback stalls, and no interpolation jitter.");
        sb.AppendLine("   - **Audio Health:** Confirm audio opens cleanly with real non-zero PCM output (no silence, `DEVICE_STALL_MS` spam, movie FIFO underruns/chops, or wrong-speed pitch drift).");
        sb.AppendLine("   - **Controls, Cursor, Menu Mouse, Intro Skips & Saves Sync:** Confirm `userdata/settings.json` loads cleanly, cursor stays hidden at boot and after 1s idle, Mouse Menus hover/click/back works, opening logos/intros skip cleanly via click/key without aborting cutscenes, " + (string.Equals(platformId, PlatformIds.N64, StringComparison.OrdinalIgnoreCase) ? "`ControllerAndRumblePak` (`userdata/memcard/controller_pak_p1.pak` + rumble) initializes on Port 1, " : "") + "and `F1`/`F5`/`F8`/`F9`/`F12` hooks behave cleanly.");
        sb.AppendLine("3. **Automate Fixes & Re-Verify:**");
        sb.AppendLine("   - For **anything** that looks, sounds, or paces \"off\", trace the root cause in `port/` or `semantic/<Game>/decomp/` (cross-checking against read-only `recomp/`), fix it cleanly, rebuild, and re-run a **fresh full 30-second capture & inspection pass**.");
        sb.AppendLine("   - Repeat the 30-second test -> fix -> rebuild loop until an entire 30-second vanilla run passes with zero visual, audio, timing, or stability anomalies, then run `powershell -NoProfile -ExecutionPolicy Bypass -File \"" + Path.Combine(kilnRoot, "tools", "verify_port.ps1") + "\" -PortDir \"" + pcPortDir + "\"` and confirm clean exit.");
        sb.AppendLine();

        AppendPcPortPrerequisitesPhase(sb, kilnRoot, platformId, platformLabel, isFullRun: false);

        sb.AppendLine("## Living Decomp Backport, GDDS Harvest & Final Report");
        sb.AppendLine("- **Living Decomp Backport:** Whenever porting or 30-second debugging confirms what an unknown constant (`0xDU`), struct field (`flags_150`), or unnamed global (`gMod###_*`) controls in-game, immediately backport the confirmed name into `semantic/<Game>/decomp/` (`include/`, `src/game/`, `config/symbol_addrs.txt`).");
        sb.AppendLine("- **GDDS Knowledge Harvest (Post-Port):** After the clean 30-second smoke test and Phase 3 prerequisite verification pass, harvest any newly solved cross-game/platform runtime, renderer, microcode, audio, input, save, or crash fixes (`symptom -> root cause -> exact fix -> verification`) into the matching GDDS shelf (`agent_docs/extras/codex/<platform>/` or `agent_docs/extras/`) + its `000` triage table + `agent_docs/GDDS.md`. Record only verified facts and never write into read-only `reference_library/`.");
        sb.AppendLine("- **Refresh Kiln State:** Run `\"" + kilnExe + "\" --status-json` after completing the port, Phase 3 prerequisite verification, and clean 30-second smoke test.");
        sb.AppendLine("- **Final Report:** Only hand off a completion notice once capabilities are `100%` wired, the vanilla 30-second live smoke-test passes, AND every matching Phase 3 `Prerequisite` blueprint is implemented and re-verified live. Report capability score, final `.exe` path, what the 30-second smoke test observed, every defect automatically diagnosed and fixed, applied Prerequisite blueprints, any backported decomp symbols, and any harvested GDDS entries.");

        return sb.ToString();
    }

    public static string BuildFullRunPrompt(
        GameCanvasSnapshot snapshot,
        string hubRoot,
        ToolchainManagerService toolchain,
        string? userLlmNotes = null,
        bool downloadToolsAsNeeded = true)
    {
        string kilnRoot = ResolveKilnRoot(hubRoot, toolchain);
        string kilnExe = ResolveKilnExePath(kilnRoot);
        string platformId = (snapshot.PlatformId ?? "").Trim().ToLowerInvariant();
        string platformLabel = FormatPlatformLabel(platformId);
        string title = string.IsNullOrWhiteSpace(snapshot.Title) ? "Selected Game" : snapshot.Title.Trim();

        string semanticDir = !string.IsNullOrWhiteSpace(snapshot.SemanticDir)
            ? snapshot.SemanticDir
            : Path.Combine(kilnRoot, "semantic", title);
        string decompDir = !string.IsNullOrWhiteSpace(snapshot.DecompDir)
            ? snapshot.DecompDir
            : Path.Combine(semanticDir, "decomp");
        string pcPortDir = !string.IsNullOrWhiteSpace(snapshot.PcPortDir)
            ? snapshot.PcPortDir
            : Path.Combine(kilnRoot, "pc port", title);
        string mediaPath = !string.IsNullOrWhiteSpace(snapshot.RomFilePath)
            ? snapshot.RomFilePath
            : (!string.IsNullOrWhiteSpace(snapshot.PcInstallDir)
                ? snapshot.PcInstallDir
                : "(not linked yet — inspect Workspace / roms/ or ask user only if missing)");
        string exportDir = ResolveExportDir(kilnRoot, semanticDir, title);
        string scriptsDir = Path.Combine(kilnRoot, "toolchain", "bundled", "golem-semantic-scripts");
        string verifyScript = Path.Combine(scriptsDir, "semantic_verify.py");
        string initHeadersScript = Path.Combine(scriptsDir, "init_clean_headers.py");
        string guestLayoutScript = Path.Combine(scriptsDir, "guest_layout_gen.py");
        string bridgeGenScript = Path.Combine(scriptsDir, "semantic_bridge_gen.py");
        string engineSuiteDir = Path.Combine(kilnRoot, "toolchain", "bundled", "engine-quarantine-suite");
        string quarantineScript = Path.Combine(engineSuiteDir, "engine_quarantine.py");
        string classRebuilderScript = Path.Combine(engineSuiteDir, "cpp_class_rebuilder.py");
        string ppcFnpackScript = Path.Combine(engineSuiteDir, "ppc_fnpack.py");
        DecompTelemetrySnapshot? telemetry = TryReadDecompTelemetry(decompDir);
        bool isWiiU = string.Equals(platformId, PlatformIds.WiiU, StringComparison.OrdinalIgnoreCase);
        long studioBytes = telemetry?.StudioCodeBytes > 0 ? telemetry.StudioCodeBytes : snapshot.TotalCodeBytes;
        long quarantinedBytes = telemetry is { HasSummaryJson: true }
            ? (telemetry.EngineQuarantinedCodeBytes + telemetry.SdkCodeBytes)
            : (snapshot.Appraisal?.SdkCodeBytes ?? 0);
        long fullBinaryBytes = studioBytes > 0 && quarantinedBytes > 0 ? studioBytes + quarantinedBytes : 0;
        bool hasLargeQuarantine = fullBinaryBytes > studioBytes
            && (quarantinedBytes >= studioBytes || quarantinedBytes >= 1024L * 1024L);
        bool isEngineQuarantinedMode = isWiiU || telemetry?.HasEngineQuarantine == true || hasLargeQuarantine;

        var sb = new StringBuilder();
        sb.AppendLine($"# Autonomous End-to-End Decompilation & PC Port Mission — {title} ({platformLabel})");
        sb.AppendLine();
        sb.AppendLine("Carry this project all the way from its current state through a complete, verified **Stage 0–5 clean C99 decompilation** AND a standalone **native Windows PC port**, working autonomously end-to-end without stopping for routine check-ins.");
        sb.AppendLine();

        sb.AppendLine("## Workspace & Current Snapshot");
        sb.AppendLine($"- **Game:** `{title}`");
        sb.AppendLine($"- **Platform:** `{platformLabel}` (`{platformId}`)");
        sb.AppendLine($"- **Kiln Root:** `{kilnRoot}`");
        sb.AppendLine($"- **Agent Entrypoint:** `{Path.Combine(kilnRoot, "FOR_AGENTS.md")}`");
        sb.AppendLine($"- **Live State JSON:** `{Path.Combine(kilnRoot, "golem_context.json")}`");
        sb.AppendLine($"- **Retail Media / Source (READ-ONLY):** `{mediaPath}`");
        sb.AppendLine($"- **Semantic Decomp Dir:** `{semanticDir}`");
        sb.AppendLine($"- **PC Port Dir:** `{pcPortDir}`");
        sb.AppendLine($"- **Reference Library (READ-ONLY VANILLA):** `{Path.Combine(kilnRoot, "reference_library")}` (check `reference_library[]` in `golem_context.json` for vanilla upstream decomps & PC ports to accelerate SDK/struct/renderer decisions — never modify them)");
        sb.AppendLine($"- **Current Progress:** Decomp {DescribeCurrentDecompState(snapshot)} | PC Port {DescribeCurrentPortState(snapshot)}");
        if (hasLargeQuarantine)
        {
            long studioFnsCount = telemetry?.GameTotalFns > 0
                ? telemetry.GameTotalFns
                : (snapshot.Appraisal?.GameFunctions ?? 0);
            string fnsLabel = studioFnsCount > 0 ? $"~{studioFnsCount:N0} studio gameplay fns — " : "";
            sb.AppendLine($"- **Studio Decomp Scope (Black Box Code):** **`{FormatCodeSizeCompact(studioBytes)} / {FormatCodeSizeCompact(fullBinaryBytes)}`** ({fnsLabel}{FormatCodeSizeCompact(quarantinedBytes)} of stock engine / middleware / SDK code is quarantined; **lift ONLY the studio gameplay slice**)");
        }
        sb.AppendLine();

        sb.AppendLine("## Live Kiln Toolkit Appraisal Snapshot");
        sb.AppendLine("This is what Kiln currently sees in `toolchain/`. Verify these tools against the actual target binary in **Phase 0** before declaring safe unattended execution:");
        AppendToolkitTable(sb, toolchain, kilnRoot, platformId, downloadToolsAsNeeded);
        sb.AppendLine();
        sb.AppendLine($"- **Platform Pipeline Note ({platformLabel}):** {GetPlatformPipelineHint(platformId)}");
        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(userLlmNotes))
        {
            sb.AppendLine("## User Notes & Preferences");
            sb.AppendLine(userLlmNotes.Trim());
            sb.AppendLine();
        }

        AppendPhase0ToolkitBlock(
            sb,
            kilnRoot,
            platformId,
            platformLabel,
            title,
            "Read `FOR_AGENTS.md`, `golem_context.json`, and `agent_docs/TOOLCHAIN_REFERENCE.md`.",
            "Inspect the retail media / executable (`intake` or read-only `roms/`), check the platform toolchain scope above, and confirm you actually have every compiler, static recompiler/lifter, extractor, renderer, audio library, and script needed to go from current state -> Stage 5 -> working Windows `.exe`.",
            $"\"Safe to walk away — I've verified Kiln's toolkit has everything needed for {title} ({platformLabel}). I will keep working autonomously until all 6 decomp stages (Stages 0–5: 100% Decomp Ready) and the native Windows PC port (100% PC Port Ready) are complete and verified.\"",
            downloadToolsAsNeeded);

        sb.AppendLine("## Phase 1 — Complete Clean-Room Decompilation (All 6 Stages: Stages 0–5)");
        sb.AppendLine("Read `agent_docs/SEMANTIC_WORKFLOW.md` first. Work strictly inside `semantic/<Game>/`. Complete every stage to 100%:");
        sb.AppendLine("1. **Stage 0 — Intake & Truth Oracle:** Extract/identify sections cleanly (never modifying retail media) and generate/verify the executable Truth Oracle baseline (`recomp/src/`).");
        if (isEngineQuarantinedMode)
        {
            sb.AppendLine($"2. **Stage 1 — Symbols & 3-Tier Engine/SDK Quarantine:** Run `python \"{quarantineScript}\" --repo \"{decompDir}\"` to quarantine stock engine/middleware/SDK code (UE3/PhysX/Scaleform/Wwise/Bink/SDK) and isolate the true studio gameplay slice{(hasLargeQuarantine ? $" (`{FormatCodeSizeCompact(studioBytes)} / {FormatCodeSizeCompact(fullBinaryBytes)}`)" : "")}.");
            sb.AppendLine($"3. **Stage 2 — Class Map, Types, Structs & Globals (Phase 1 Skeleton):** Run `python \"{classRebuilderScript}\" --repo \"{decompDir}\" --only-studio --emit-docs` to build `docs/studio_classes.md`, then scaffold clean-room HW/SDK headers via `python \"{initHeadersScript}\" --platform {platformId} --repo \"{decompDir}\"` and audit 32-bit guest layout headers (`*_layouts.h`) via `python \"{guestLayoutScript}\" --audit \"{decompDir}\"`.{(isWiiU ? $" Extract per-class PowerPC oracle bundles with `python \"{ppcFnpackScript}\" --repo \"{decompDir}\" --class <ClassName> --limit 8`." : "")}");
        }
        else
        {
            sb.AppendLine("2. **Stage 1 — Symbols & SDK Quarantine:** Recover symbol map (`config/symbol_addrs.txt`) and quarantine standard vendor SDK/CRT libraries cleanly.");
            sb.AppendLine($"3. **Stage 2 — Types, Structs & Globals (Phase 1 Skeleton):** Scaffold clean-room HW/SDK headers via `python \"{initHeadersScript}\" --platform {platformId} --repo \"{decompDir}\"` (`include/hw/` + `include/sdk/`, never `src/sce/`/`src/libultra/`/`src/psyq/`). Recover ONE canonical set of shared typed structs in `include/types/` (zero per-wave `*W\\d+*`/`*PartXX*` duplicates — enforced by `wave-struct-dup`), generate/audit 32-bit guest layout headers (`*_layouts.h`) via `python \"{guestLayoutScript}\" --audit \"{decompDir}\"`, and name globals in `config/symbol_addrs.txt` *before* final C lifting. Declare shared globals once at include-chain roots, and leave honest typed `TODO` slots (`Partial`) rather than hiding offsets in helper macros.");
        }
        string ps2HeaderRule = string.Equals(platformId, PlatformIds.Ps2, StringComparison.OrdinalIgnoreCase)
            ? " **NO `sdk/ee_sdk.h` IN HEADERS:** Never `#include \"sdk/ee_sdk.h\"` in any `.h` file (K&R `()` declarations break `semantic_bridge.h`/`stage4_oracle_adapters.c`); include it only inside `.c` files wrapped in `#pragma clang diagnostic ignored \"-Wdeprecated-non-prototype\"`."
            : "";
        sb.AppendLine($"4. **Stage 3 — Clean Studio C99 (Phase 2 Bottom-Up 5–10 Fn Batches):** Lift gameplay & engine code bottom-up (leaf functions first) into focused subsystem modules (`decomp/src/game/<subsystem>/`, plain-English 1–2 line header comments, no `*_band_XX_wY` or `*_w10_*` leaks, no foreign `kf4` templates). **Zero Cheating:** zero pointer-box wrappers (`*_Ref*()`, `(uintptr_t)ptr + off`), zero disguised register names (`p_arg_*`, `arg0`, `tmp_*`, `loc_*`, `stk_*`, `uVar*`), zero goto-emulation `flow_block` loops, zero raw memory/MMIO hex literals in `.c` (put hardware MMIO macros in headers), zero `D_`/`func_`/`jtbl_` hex names in comments, zero **bulk mechanical `m2c` AST-lifting bypasses** (never run one-sweep Python converters or emit `local_slot_XX`/`frame_sp` scalars, mass `(void)` dead-store suppressions, `*_view_*`/`*_w32`/`*_varw`/`*_as_vt`/`*_stack_addr` wrappers, `saved_val_2`/`acc_val_3`/`f_tmp_2` register chains, pattern function names `*_Proc_N`/`*_StepMethod_N`/`*_EvalFloat_N`/`*_VtableN_SlotN`, or offset-placeholder struct fields `field_XXXX`/`fval_XXXX`/`ptr_XXXX` — decode real stack structs like `Vec4f`/`Mat44` and domain names per batch), and **zero phantom local `extern` aliases** (trace every callee/global in `asm/` + `recomp/src/` + `config/symbol_addrs.txt`; unify cross-subsystem prototypes via `void *` instead of `.c` pointer casts). **Parallel Wave Isolation Protocol:** when scaling with parallel workers, each worker writes ONLY its own new `.h`/`.c` files + manifest JSON (never shared metadata/globals/adapters) and integrates centrally after auditing 0 collisions.{ps2HeaderRule} **Evidence-Backed Constant Naming:** trace callers/writers to name universal sentinels (`0xFFU`/`-1`) and proven constants in `#define`/`enum`, and never hallucinate unproven state names (leave honest neutral constants or factual inline comments instead). Verify every batch with `-std=gnu99 -O2 -Wall -Wextra -Werror` and `python \"{verifyScript}\" --repo \"{decompDir}\" --strict`.");
        sb.AppendLine($"5. **Stage 4 — Oracle Verify & 64-Bit/32-Bit Shadow Law:** Keep `recomp/` strictly read-only, register overrides and populate `\"headers\"` in `semantic_overrides.json`, emit self-contained `semantic_bridge.h`/`semantic_bridge.c` + shadow harness (`python \"{bridgeGenScript}\" --platform {platformId} --manifest \"{Path.Combine(decompDir, "config", "semantic_overrides.json")}\" --emit-harness`), compile and run with `-DVERIFY_SEMANTIC=1 -DSEMANTIC_BRIDGE_INCLUDE_HEADERS=1` (zero `-include` workarounds; `build/semantic_verify_report.json` with genuine runtime `shadow_fns > 0`, `shadow_calls > 0`, `0` errors). **Shadow Law:** mark pure scalar functions `\"shadow_pure\"` and flat pointer-free-struct void/scalar functions `\"shadow_struct\"` (never pad eligible ones as `trace_only`); mark pointer-returning, pointer/vtable-bearing-struct, nested-pointer-deref, and variadic functions `\"trace_only\"` and **omit `\"...\"`** from `args[]` in `semantic_overrides.json`. Verify `--strict --require-shadow`.");
        sb.AppendLine($"6. **Stage 5 — Decomp Ready & Sanitized Export:** Pass `python \"{verifyScript}\" --repo \"{decompDir}\" --strict --require-polish --require-shadow` at **100% (`5/5` gates, `shadow_calls > 0`, `0` lint, `0` unresolved externs, `nul_corrupt_files = 0` via `[NUL-CORRUPT]` guard, `100%` Clang)**: zero hex globals (`D_XXXXXXXX`), zero `func_XXXXXXXX` references/comments, zero raw pointer-cast helpers, modular file sizes (never delete/ignore NUL-corrupted files — recover or re-author cleanly); then generate the ROM-free export via `\"{kilnExe}\" --export-decomp \"{title}\"` and re-run `python \"{verifyScript}\" --repo \"{exportDir}\" --strict --require-polish` post-export. Also run a **GDDS Knowledge Harvest** (`agent_docs/GDDS.md` + `agent_docs/extras/codex/<platform>/`) for any newly proven, reusable compiler/SDK/overlay/engine findings.");
        sb.AppendLine();

        sb.AppendLine("## Phase 2 — Standalone Native Windows PC Port");
        sb.AppendLine("Read `agent_docs/PC_PORT_WORKFLOW.md` first. Build the complete port inside `pc port/<Game>/`:");
        sb.AppendLine("1. **64-Bit Host (`x64`) vs. 32-Bit Guest RDRAM Safety & Template Reuse:** Every Kiln console PC port is compiled as a **64-bit (`x64`)** executable running a **32-bit guest RDRAM** buffer (`sizeof(void *) == 8` vs `4` on console) — **NEVER cast `rdram + guest_addr` directly to a decomp C struct containing native `T *` pointer fields** (every field after a pointer shifts by `+4`/`+8+` bytes on x64 and corrupts RDRAM!). Always read/write RDRAM via verified 32-bit byte offsets (`READ32`/`WRITE32`, `u32` guest pointers, or `_Static_assert`-checked 32-bit `*_layouts.h` headers from `guest_layout_gen.py`). Reuse proven Kiln port patterns (for PS2, start from `toolchain/bundled/ps2-port-core/` via `tools/sync_ps2_port_core.ps1`; for N64, use `RT64` + `N64ModernRuntime`; for PC, use MinHook/SDL2/DXVK) without copying donor gameplay hacks or breaking clean-room staging.");
        sb.AppendLine("2. Implement all standard Kiln PC Port capabilities across Display (windowed/borderless/fullscreen, native resolution default until raised by user, frame rate, VSync), Graphics (hardware PC renderer, MSAA, widescreen fix where applicable), Controls (XInput/DirectInput + keyboard, F1 overlay with proper windowed menu behavior), Saves (folder memory card + F5/F9 quick save), and System (audio volume/mute, portable `userdata/settings.json`, F12 bug-report packager to `userdata/reports/`, standalone `.exe`), **plus mandatory built-in Mouse Menus & Intro Skips** (`blueprints/universal-menu-mouse-ux.md`: point-and-click menus across all control styles, 1s idle retro pixel cursor, and click/key intro & logo skips without skipping cutscenes), **plus for N64 ports mandatory Virtual Controller Pak & Rumble Combo Pak** (`blueprints/n64-controller-rumble-pak.md`: `ultramodern::input::Pak::ControllerAndRumblePak`, persistent `userdata/memcard/controller_pak_p1.pak`, SDL rumble, `osPfs*` + `osMotor*` shims), **plus tracked Siloed `mods/` (`A -> Z`) in a single unified `<Game>Port.exe`** (no separate `_Vanilla.exe` or `--vanilla` flag; track all mods done to the port under `mods/<folder>/mod.json` loaded A -> Z with `Z_` override naming, register them in Kiln's **Mods** workspace, and expose `F1 -> Mods` with **Blueprints** on top, **Custom Mods** underneath, checkboxes + `Save & Reload Port` with the F5/F9 save-state warning).");
        sb.AppendLine("3. Compile cleanly with zero errors, verify semantic C99 bridge linkage, run `\"" + Path.Combine(kilnRoot, "tools", "verify_port.ps1") + "\" -PortDir \"" + pcPortDir + "\"`, and run real 30-second vanilla startup/smoke tests against the built executable.");
        AppendPcPortPrerequisitesPhase(sb, kilnRoot, platformId, platformLabel, isFullRun: true);
        sb.AppendLine("5. **Living Decomp Backport & GDDS Knowledge Harvest:** Cross-check any modified/overridden semantic function against read-only `recomp/` before editing, and whenever porting or debugging proves what an unknown constant (`0xDU`), struct field (`flags_150`), or unnamed global actually controls in-game, backport the confirmed name into `semantic/<Game>/decomp/` (`include/`, `src/game/`, and `config/symbol_addrs.txt`). Harvest any newly solved cross-game runtime, renderer, microcode, audio, input, or crash fixes (`symptom -> root cause -> exact fix`) into `agent_docs/GDDS.md` and the matching GDDS shelf.");
        sb.AppendLine();

        sb.AppendLine("## Overnight Autonomy Rules");
        sb.AppendLine("- **Never** stop between stages to ask \"should I continue?\" — push forward from Stage 0 -> Stage 5 -> built PC port until every milestone is verified green.");
        sb.AppendLine("- **Retail media is strictly read-only** (`roms/` and external source folders). Never ship `.iso`, `.chd`, `.bin`, `.cue`, `.z64`, `.v64`, `.n64`, or `.img` in `exports/` or `releases/`.");
        sb.AppendLine($"- **Keep Kiln Observer live:** Refresh `docs/progress/summary.json` and run `\"{kilnExe}\" --status-json` after major milestones.");
        sb.AppendLine("- **Debug iteratively:** When a compiler, linker, oracle, or runtime issue hits, inspect logs/assemblies/traces and fix the root cause instead of stopping.");
        sb.AppendLine("- **Final Report:** Only conclude once Stage 5 is `100% (5/5)` AND the PC port `.exe` builds and passes smoke testing. Summarize final Stage 0–5 percentages (including honest `game=` vs. `semantic=` counts, `shadow_fns` vs. `trace_only` override breakdown, `shadow_calls`/`shadow_mismatches`, and `nul_corrupt_files=0`), PC Port capability score, verification commands run, harvested GDDS entries, and the final `.exe` path.");

        return sb.ToString();
    }

    public static string BuildModPrompt(
        ModProjectEntry project,
        ModDiffSummary? diff,
        string hubRoot,
        ToolchainManagerService toolchain,
        string? userLlmNotes = null)
    {
        string kilnRoot = ResolveKilnRoot(hubRoot, toolchain);
        string title = string.IsNullOrWhiteSpace(project.Title) ? "Selected Mod" : project.Title.Trim();
        string kilnExe = ResolveKilnExePath(kilnRoot);

        var sb = new StringBuilder();
        sb.AppendLine($"# Kiln Modding Mission — {title}");
        sb.AppendLine();
        sb.AppendLine("Work inside this project's canonical Kiln mod workspace while keeping the Vanilla baseline untouched and personal saves isolated inside `User Data/`.");
        sb.AppendLine();

        sb.AppendLine("## Mod Workspace & Folder Contract");
        sb.AppendLine($"- **Project:** `{title}` (`{project.Origin}` · `{project.Status}`)");
        sb.AppendLine($"- **Workspace Root:** `{project.WorkspaceRoot}`");
        sb.AppendLine($"- **Manifest:** `{Path.Combine(project.WorkspaceRoot, ModWorkspaceService.ManifestFileName)}`");
        sb.AppendLine($"- **Vanilla Baseline (`READ-ONLY`):** `{project.VanillaPath}`");
        sb.AppendLine($"- **Modded Playable Build (`LIVE WORKING COPY`):** `{project.ModdedPath}`");
        sb.AppendLine($"- **Workshop (`SOURCE / TOOLS / DOCS / SNAPSHOTS`):** `{project.WorkshopPath}`");
        if (!string.IsNullOrWhiteSpace(project.DecompPath))
        {
            sb.AppendLine($"- **Decomp Intelligence (`READ-ONLY`):** `{project.DecompPath}`");
        }
        if (!string.IsNullOrWhiteSpace(project.ExeRelativePath))
        {
            sb.AppendLine($"- **Target Executable:** `{project.ExeRelativePath}`");
        }
        if (project.UseHardlinks)
        {
            sb.AppendLine("- **Hardlink Mode Enabled:** NEVER edit existing files in `Modded/` in place if they might still be hardlinked to `Vanilla/` — always unlink/delete or write to a temp file and `Move` over the destination.");
        }
        if (diff is not null)
        {
            sb.AppendLine($"- **Current Live Delta:** {diff.TotalChangedCount} file(s) changed ({diff.AddedCount} added, {diff.ModifiedCount} modified, {diff.DeletedCount} deleted)");
        }
        sb.AppendLine();

        string blueprintsDir = BlueprintService.ResolveBlueprintsRoot(kilnRoot);
        if (!Directory.Exists(blueprintsDir))
        {
            string fallbackDir = new WorkspaceRegistryService().BlueprintsRoot;
            if (Directory.Exists(fallbackDir))
            {
                blueprintsDir = fallbackDir;
            }
        }
        List<BlueprintItem> allBlueprints = BlueprintService.ScanBlueprints(blueprintsDir);
        var bpById = allBlueprints.ToDictionary(b => b.Id, StringComparer.OrdinalIgnoreCase);

        sb.AppendLine("## Mod Scope — Blueprints vs Custom");
        if (!string.IsNullOrWhiteSpace(project.ModOverview))
        {
            sb.AppendLine($"- **What This Mod Does:** {project.ModOverview.Trim()}");
        }
        sb.AppendLine("### Associated Blueprints");
        if (project.BlueprintIds.Count == 0)
        {
            sb.AppendLine("- (None associated yet — custom-only mod)");
        }
        else
        {
            foreach (string bpId in project.BlueprintIds)
            {
                if (bpById.TryGetValue(bpId, out BlueprintItem? bp))
                {
                    sb.AppendLine($"- **{bp.Title}** (`{bp.Id}` · {bp.PlatformsLabel})");
                    foreach (string item in bp.Checklist)
                    {
                        sb.AppendLine($"  - {item}");
                    }
                }
                else
                {
                    sb.AppendLine($"- `{bpId}`");
                }
            }
        }
        sb.AppendLine("### Custom Changes");
        if (project.CustomScopeNotes.Count == 0)
        {
            sb.AppendLine("- (None recorded yet — document bespoke changes here and in golem_mod.json)");
        }
        else
        {
            foreach (string note in project.CustomScopeNotes)
            {
                sb.AppendLine($"- {note}");
            }
        }
        sb.AppendLine();

        sb.AppendLine("## Rules");
        sb.AppendLine("1. **Never modify `Vanilla/`** or files outside this project's `Modded/` & `workshop/` folders.");
        sb.AppendLine("2. **Keep `Modded/` clean:** Place C++/port source code, build scripts, `.blend`/`.psd` sources, and `MOD_NOTES.md` inside `workshop/src/`, `workshop/tools/`, and `workshop/docs/`. Only compiled runtime binaries, configs, and modified game assets go in `Modded/`.");
        sb.AppendLine("3. **Personal Files:** Store saves, keybinds, and runtime logs inside `Modded/User Data/` (or configured `preserve_paths`) so Kiln never leaks them into mod exports.");
        sb.AppendLine("4. **Expose Tunables:** When creating configurable parameters, register them in `workshop/tunables.json` so the user can tweak sliders/toggles directly in Kiln's **Tunables** inspector.");
        sb.AppendLine("5. **64-Bit Port vs. 32-Bit Console RDRAM Rule:** All Kiln console PC ports (`N64`, `PS1`, `PS2`) are **64-bit (`x64`)** binaries running 32-bit guest RDRAM. **NEVER cast `rdram + guest_addr` to a decomp struct containing native C pointers (`T *`)** — pointer size doubles from 4 to 8 bytes and shifts every subsequent field! Always read/write RDRAM via verified 32-bit byte offsets (`READ32`/`WRITE32`, `u32` guest pointers, or `_Static_assert`-checked 32-bit guest layout headers from `guest_layout_gen.py`), and run `tools/verify_port.ps1` after building.");
        sb.AppendLine();

        bool isSdkMod = string.Equals(project.Origin, ModOriginIds.CommunitySdkMod, StringComparison.OrdinalIgnoreCase);
        bool isRecompMod = string.Equals(project.Origin, ModOriginIds.CommunityRecompMod, StringComparison.OrdinalIgnoreCase);
        if (isSdkMod)
        {
            ModSdkContract? contract = CommunityPortService.LoadModContract(project);
            sb.AppendLine("## Official Port Mod SDK Contract (`workshop/mod_contract.json`)");
            if (!string.IsNullOrWhiteSpace(project.UpstreamPortUrl))
            {
                sb.AppendLine($"- **Upstream Port:** `{project.UpstreamPortUrl}`");
            }
            if (!string.IsNullOrWhiteSpace(project.ReferenceSdkPath ?? project.DecompPath))
            {
                sb.AppendLine($"- **Attached Decomp / Reference SDK (`READ-ONLY`):** `{project.ReferenceSdkPath ?? project.DecompPath}` (use symbol names, structs, and constants from this decomp as your SDK!)");
            }
            if (contract is not null)
            {
                string modRoot = CommunityPortService.ResolveEffectiveModRoot(project, contract);
                sb.AppendLine($"- **Target Mod Folder in `Modded/`:** `{modRoot}/`");
                sb.AppendLine($"- **Package Format:** `{contract.PackageFormat}` (`{contract.PackageExtension}`)");
                if (contract.RequiredFiles.Count > 0)
                {
                    sb.AppendLine($"- **Required SDK Files inside `{modRoot}/`:** `{string.Join("`, `", contract.RequiredFiles)}`");
                }
            }
            sb.AppendLine("- **Strict SDK Isolation Rule:** Stage ALL mod deliverables strictly inside the contracted folder under `Modded/` — do **not** modify the base port `.exe`/DLLs or core game assets outside it so the mod installs/validates/exports cleanly in the port's native format.");
            sb.AppendLine();
        }
        else if (isRecompMod)
        {
            sb.AppendLine("## Community Recomp Workflow (Targeted RE + Mod)");
            sb.AppendLine($"- **Approach:** `{project.ModApproach ?? ModApproachIds.SourceFork}`");
            if (!string.IsNullOrWhiteSpace(project.UpstreamPortUrl))
            {
                sb.AppendLine($"- **Upstream Port / Recomp:** `{project.UpstreamPortUrl}`");
            }
            if (!string.IsNullOrWhiteSpace(project.PortSourcePath))
            {
                sb.AppendLine($"- **Local Port Source Repo:** `{project.PortSourcePath}`");
            }
            if (!string.IsNullOrWhiteSpace(project.ReferenceSdkPath ?? project.DecompPath))
            {
                sb.AppendLine($"- **Attached Decomp / Reference SDK (`READ-ONLY`):** `{project.ReferenceSdkPath ?? project.DecompPath}`");
            }
            sb.AppendLine("- **Targeted RE Rule:** Do NOT waste time decompiling the entire game. Locate and lift/understand ONLY the specific functions, structs, globals, or hook sites needed by this mod, build/stage source patches cleanly, and copy only final runtime outputs into `Modded/`.");
            sb.AppendLine();
        }

        sb.AppendLine("## Linked Misc / Modding Tools");
        foreach (ToolchainToolDef tool in toolchain.GetToolsForScope("misc"))
        {
            ToolchainScanResult scan = toolchain.InspectTool(tool, kilnRoot);
            if (scan.Status != ToolchainStatus.NotInstalled && !string.IsNullOrWhiteSpace(scan.ResolvedPath))
            {
                sb.AppendLine($"- `{tool.Id}` ({tool.Name}): `{scan.ResolvedPath}`");
            }
        }
        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(userLlmNotes))
        {
            sb.AppendLine("## User Notes & Preferences");
            sb.AppendLine(userLlmNotes.Trim());
            sb.AppendLine();
        }

        sb.AppendLine("## Kiln CLI Hooks");
        sb.AppendLine($"- Check live delta: `\"{kilnExe}\" --mod-status \"{title}\"`");
        sb.AppendLine($"- Save snapshot: `\"{kilnExe}\" --mod-snapshot \"{title}\" --name \"Before next feature\"`");
        sb.AppendLine($"- Export clean release zip: `\"{kilnExe}\" --mod-export \"{title}\"`");

        return sb.ToString();
    }

    public static string BuildAppraisePortSdkPrompt(
        ModProjectEntry project,
        string hubRoot,
        string? userLlmNotes = null)
    {
        string kilnRoot = ResolveKilnRoot(hubRoot, null);
        string contractPath = CommunityPortService.GetContractPath(project);
        var sb = new StringBuilder();
        sb.AppendLine($"# Appraise Community Port Mod SDK — {project.Title}");
        sb.AppendLine();
        sb.AppendLine("Inspect the community port's official mod loader, documentation, and example mods so Kiln enforces the exact official mod format from day one.");
        sb.AppendLine();
        sb.AppendLine("## Inputs");
        sb.AppendLine($"- **Port Release (`Vanilla/` — `READ-ONLY`):** `{project.VanillaPath}`");
        if (!string.IsNullOrWhiteSpace(project.PortSourcePath))
        {
            sb.AppendLine($"- **Local Port Source Repo (`READ-ONLY`):** `{project.PortSourcePath}`");
        }
        if (!string.IsNullOrWhiteSpace(project.UpstreamPortUrl))
        {
            sb.AppendLine($"- **Upstream Port URL:** `{project.UpstreamPortUrl}`");
        }
        if (!string.IsNullOrWhiteSpace(project.ReferenceSdkPath ?? project.DecompPath))
        {
            sb.AppendLine($"- **Attached Decomp / Reference SDK (`READ-ONLY`):** `{project.ReferenceSdkPath ?? project.DecompPath}`");
        }
        sb.AppendLine($"- **Target Contract File to Update:** `{contractPath}`");
        sb.AppendLine($"- **Playable Mod Workspace:** `{project.ModdedPath}`");
        sb.AppendLine();
        sb.AppendLine("## What to Capture into `workshop/mod_contract.json`");
        sb.AppendLine("1. Inspect READMEs, `modding/`, `mods/`, CMake/C++ mod-loader source, and sample mod manifests (checking both `Vanilla/` and `UpstreamPortUrl` if accessible).");
        sb.AppendLine("2. Update `workshop/mod_contract.json` with exact verified values:");
        sb.AppendLine("   - `mod_root_in_game`: exact relative folder under `Modded/` where mods are discovered (e.g. `mods/<mod_id>`).");
        sb.AppendLine("   - `package_format` (`\"zip\"`, `\"custom_ext\"`, `\"folder_only\"`) & `package_extension` (e.g. `\".hlmod\"`, `\".nrm\"`, `\".zip\"`).");
        sb.AppendLine("   - `include_mod_root_folder`: whether the root folder inside `Modded/` is preserved inside the distributed archive.");
        sb.AppendLine("   - `required_files`: exact manifest/entry files required by the port (e.g. `[\"manifest.json\"]` or `[\"mod.toml\"]`).");
        sb.AppendLine("   - `allowed_extensions` & `sdk_docs_paths`: valid asset/script extensions and docs paths.");
        sb.AppendLine("3. Scaffold a minimal valid starter manifest inside `Modded/<mod_root_in_game>/` if missing, and verify **Validate Contract** in Kiln passes cleanly.");
        sb.AppendLine($"4. Read `{Path.Combine(kilnRoot, "agent_docs", "MODDING_WORKFLOW.md")}` for the full contract schema.");
        if (!string.IsNullOrWhiteSpace(userLlmNotes))
        {
            sb.AppendLine();
            sb.AppendLine("## User Notes");
            sb.AppendLine(userLlmNotes.Trim());
        }
        return sb.ToString();
    }

    public static string BuildExposeTunablesPrompt(ModProjectEntry project)
    {
        string tunablesPath = ModWorkspaceService.GetTunablesFilePath(project);
        return $$"""
            Expose configurable mod parameters for **{{project.Title}}** into `{{tunablesPath}}` so Golem renders them as Godot-style sliders, numbers, and toggles in the **Tunables** tab.

            ## Target Schema (`{{tunablesPath}}`)
            ```json
            {
              "schema_version": 1,
              "tunables": [
                {
                  "id": "player_jump_height",
                  "group": "Player",
                  "label": "Jump Height",
                  "description": "Vertical jump velocity",
                  "type": "number",
                  "file": "relative/path/in/Modded.cfg",
                  "binding": "key_value",
                  "key": "jump_height",
                  "min": 1.0,
                  "max": 12.0,
                  "step": 0.5,
                  "default_value": "3.0"
                }
              ]
            }
            ```
            - `type`: `"number"` | `"int"` | `"bool"` | `"string"`
            - `binding`: `"key_value"` (`key = value`), `"json_path"` (`a.b.c`), or `"regex"` (`pattern` with capture group 1)
            - `file`: relative to `{{project.ModdedPath}}` (or prefixed with `workshop/` for `{{project.WorkshopPath}}`).
            """;
    }

    public static void RunSelfTest(string hubRoot, ToolchainManagerService toolchain)
    {
        var n64Mock = new GameCanvasSnapshot
        {
            PlatformId = PlatformIds.N64,
            Title = "SelfTest N64 Game",
            RomFilePath = Path.Combine(hubRoot, "roms", "n64", "SelfTest.z64"),
            SemanticDir = Path.Combine(hubRoot, "semantic", "SelfTest N64 Game"),
            PcPortDir = Path.Combine(hubRoot, "pc port", "SelfTest N64 Game"),
            PrimaryPctLabel = "0%",
            SecondaryPctLabel = "0%"
        };
        string n64Prompt = BuildFullRunPrompt(n64Mock, hubRoot, toolchain, "Prefer native resolution default.");
        if (!n64Prompt.Contains("SelfTest N64 Game", StringComparison.Ordinal)
            || !n64Prompt.Contains("Safe to walk away", StringComparison.Ordinal)
            || !n64Prompt.Contains("Phase 0", StringComparison.Ordinal)
            || !n64Prompt.Contains("Stages 0–5", StringComparison.Ordinal)
            || !n64Prompt.Contains("Native Windows PC Port", StringComparison.Ordinal)
            || !n64Prompt.Contains("universal-menu-mouse-ux.md", StringComparison.Ordinal)
            || !n64Prompt.Contains("ControllerAndRumblePak", StringComparison.Ordinal)
            || !n64Prompt.Contains("--strict --require-polish", StringComparison.Ordinal)
            || !n64Prompt.Contains("unresolved", StringComparison.OrdinalIgnoreCase)
            || !n64Prompt.Contains("Evidence-Backed", StringComparison.Ordinal)
            || !n64Prompt.Contains("Living Decomp Backport", StringComparison.Ordinal)
            || !n64Prompt.Contains("GDDS Knowledge Harvest", StringComparison.Ordinal)
            || !n64Prompt.Contains("agent_docs/GDDS.md", StringComparison.Ordinal)
            || !n64Prompt.Contains("local_slot_XX", StringComparison.Ordinal)
            || !n64Prompt.Contains("SEMANTIC_BRIDGE_INCLUDE_HEADERS", StringComparison.Ordinal)
            || !n64Prompt.Contains("nul_corrupt_files", StringComparison.Ordinal)
            || !n64Prompt.Contains("trace_only", StringComparison.Ordinal)
            || !n64Prompt.Contains("rdram + guest_addr", StringComparison.Ordinal)
            || !n64Prompt.Contains("game=", StringComparison.Ordinal)
            || !n64Prompt.Contains("Prefer native resolution default.", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("FullRunPromptService N64 prompt generation check failed.");
        }

        var ps1Mock = new GameCanvasSnapshot
        {
            PlatformId = PlatformIds.Ps1,
            Title = "SelfTest PS1 Game",
            PrimaryPctLabel = "0%",
            SecondaryPctLabel = "0%"
        };
        string ps1Prompt = BuildFullRunPrompt(ps1Mock, hubRoot, toolchain, null);
        if (!ps1Prompt.Contains("SelfTest PS1 Game", StringComparison.Ordinal)
            || !ps1Prompt.Contains("PAUSE immediately", StringComparison.Ordinal)
            || !ps1Prompt.Contains("psxiso", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("FullRunPromptService PS1 prompt generation check failed.");
        }

        string decompPrompt = BuildDecompPrompt(n64Mock, hubRoot, toolchain, "Focus on camera module first.");
        if (!decompPrompt.Contains("No-Cheat Semantic Decompilation", StringComparison.Ordinal)
            || !decompPrompt.Contains("SelfTest N64 Game", StringComparison.Ordinal)
            || !decompPrompt.Contains("--strict --require-polish", StringComparison.Ordinal)
            || !decompPrompt.Contains("Zero pointer-offset box wrappers", StringComparison.Ordinal)
            || !decompPrompt.Contains("GDDS Knowledge Harvest", StringComparison.Ordinal)
            || !decompPrompt.Contains("agent_docs/GDDS.md", StringComparison.Ordinal)
            || !decompPrompt.Contains("--ensure-toolchain n64", StringComparison.Ordinal)
            || !decompPrompt.Contains("SEMANTIC_BRIDGE_INCLUDE_HEADERS", StringComparison.Ordinal)
            || !decompPrompt.Contains("nul_corrupt_files", StringComparison.Ordinal)
            || !decompPrompt.Contains("trace_only", StringComparison.Ordinal)
            || !decompPrompt.Contains("game=", StringComparison.Ordinal)
            || !decompPrompt.Contains(OperatingSystem.IsWindows() ? "Kiln.exe" : "Kiln", StringComparison.Ordinal)
            || !decompPrompt.Contains("Kiln Root:", StringComparison.Ordinal)
            || !decompPrompt.Contains("Parallel Wave Isolation", StringComparison.Ordinal)
            || !decompPrompt.Contains("shadow_pure", StringComparison.Ordinal)
            || !decompPrompt.Contains("shadow_struct", StringComparison.Ordinal)
            || !decompPrompt.Contains("omit", StringComparison.OrdinalIgnoreCase)
            || !decompPrompt.Contains("\"...\"", StringComparison.Ordinal)
            || decompPrompt.Contains("Golem.exe", StringComparison.Ordinal)
            || decompPrompt.Contains("sdk/ee_sdk.h", StringComparison.Ordinal)
            || !decompPrompt.Contains("Focus on camera module first.", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("FullRunPromptService Decomp prompt generation check failed.");
        }

        if (n64Prompt.Contains("Golem.exe", StringComparison.Ordinal)
            || !n64Prompt.Contains(OperatingSystem.IsWindows() ? "Kiln.exe" : "Kiln", StringComparison.Ordinal)
            || !n64Prompt.Contains("Kiln Root:", StringComparison.Ordinal)
            || !n64Prompt.Contains("Parallel Wave Isolation", StringComparison.Ordinal)
            || !n64Prompt.Contains("shadow_pure", StringComparison.Ordinal)
            || !n64Prompt.Contains("shadow_struct", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("FullRunPromptService FullRun Kiln/shadow assertions failed.");
        }

        string disabledDecompPrompt = BuildDecompPrompt(n64Mock, hubRoot, toolchain, null, downloadToolsAsNeeded: false);
        if (!disabledDecompPrompt.Contains("Disabled in Settings", StringComparison.Ordinal)
            || disabledDecompPrompt.Contains("--ensure-toolchain", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("FullRunPromptService disabled auto-download prompt check failed.");
        }

        var ps2Mock = new GameCanvasSnapshot
        {
            PlatformId = PlatformIds.Ps2,
            Title = "SelfTest PS2 Game",
            RomFilePath = Path.Combine(hubRoot, "roms", "ps2", "SelfTest.iso"),
            SemanticDir = Path.Combine(hubRoot, "semantic", "SelfTest PS2 Game"),
            PcPortDir = Path.Combine(hubRoot, "pc port", "SelfTest PS2 Game"),
            PrimaryPctLabel = "100%",
            SecondaryPctLabel = "0%"
        };
        string portPrompt = BuildPcPortPrompt(ps2Mock, hubRoot, toolchain, "Test 16:9 widescreen.");
        if (!portPrompt.Contains("First 30 Seconds", StringComparison.Ordinal)
            || !portPrompt.Contains("SelfTest PS2 Game", StringComparison.Ordinal)
            || !portPrompt.Contains("universal-menu-mouse-ux.md", StringComparison.Ordinal)
            || !portPrompt.Contains("Intro Skips", StringComparison.Ordinal)
            || !portPrompt.Contains("Living Decomp Backport", StringComparison.Ordinal)
            || !portPrompt.Contains("GDDS Knowledge Harvest", StringComparison.Ordinal)
            || !portPrompt.Contains("agent_docs/GDDS.md", StringComparison.Ordinal)
            || !portPrompt.Contains("Test 16:9 widescreen.", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("FullRunPromptService PC Port prompt generation check failed.");
        }

        string n64PortPrompt = BuildPcPortPrompt(n64Mock, hubRoot, toolchain, null);
        if (!n64PortPrompt.Contains("universal-menu-mouse-ux.md", StringComparison.Ordinal)
            || !n64PortPrompt.Contains("n64-controller-rumble-pak.md", StringComparison.Ordinal)
            || !n64PortPrompt.Contains("ControllerAndRumblePak", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("FullRunPromptService N64 PC Port standards check failed.");
        }

        string ps2DecompPrompt = BuildDecompPrompt(ps2Mock, hubRoot, toolchain, null);
        if (!ps2DecompPrompt.Contains("sdk/ee_sdk.h", StringComparison.Ordinal)
            || !ps2DecompPrompt.Contains("-Wdeprecated-non-prototype", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("FullRunPromptService PS2 ee_sdk.h header guard check failed.");
        }

        string tempRoot = Path.Combine(Path.GetTempPath(), "kiln_prompt_selftest_" + Guid.NewGuid().ToString("N"));
        try
        {
            string tempDecomp = Path.Combine(tempRoot, "semantic", "MockResumeGame", "decomp");
            Directory.CreateDirectory(Path.Combine(tempDecomp, "docs", "progress"));
            Directory.CreateDirectory(Path.Combine(tempDecomp, "build"));
            File.WriteAllText(Path.Combine(tempDecomp, "build", "verify_incremental.ps1"), "Write-Host 'ALL_VERIFY_PASS'");
            File.WriteAllText(Path.Combine(tempDecomp, "docs", "progress", "summary.json"), """
                {
                  "elf": "SLUS_999.99",
                  "measures": {
                    "complete_code_percent": 30.0,
                    "semantic_verified_functions": 120,
                    "total_functions": 500,
                    "named_functions": 250,
                    "oracle_verified_functions": 120,
                    "oracle_shadow_functions": 40,
                    "oracle_trace_only_functions": 80,
                    "oracle_shadow_calls": 320,
                    "oracle_shadow_mismatches": 0
                  },
                  "categories": [
                    { "id": "game", "measures": { "matched_functions": 120, "total_functions": 400 } },
                    { "id": "sce", "measures": { "total_functions": 100 } }
                  ],
                  "authored_c": { "files": 15, "clean_files": 15, "lint_findings": 0, "unresolved_extern_unique": 0, "nul_corrupt_files": 0 },
                  "polish": { "gates_passed": 4, "gates_total": 5, "ptr_cast_helpers": 0, "oversized_files": 0 }
                }
                """);
            var resumeMock = new GameCanvasSnapshot
            {
                PlatformId = PlatformIds.Ps2,
                Title = "MockResumeGame",
                SemanticDir = Path.Combine(tempRoot, "semantic", "MockResumeGame"),
                DecompDir = tempDecomp,
                PrimaryPctLabel = "30.0%"
            };
            string resumePrompt = BuildDecompPrompt(resumeMock, hubRoot, toolchain, null);
            if (!resumePrompt.Contains("Resume Autonomous No-Cheat Semantic Decompilation", StringComparison.Ordinal)
                || !resumePrompt.Contains("SLUS_999.99", StringComparison.Ordinal)
                || !resumePrompt.Contains("280 remaining", StringComparison.Ordinal)
                || !resumePrompt.Contains("verify_incremental.ps1", StringComparison.Ordinal)
                || !resumePrompt.Contains("ALL_VERIFY_PASS", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("FullRunPromptService Resume-mode telemetry check failed.");
            }

            string wiiuDecomp = Path.Combine(tempRoot, "semantic", "MockWiiUE3Game", "decomp");
            Directory.CreateDirectory(Path.Combine(wiiuDecomp, "docs", "progress"));
            File.WriteAllText(Path.Combine(wiiuDecomp, "docs", "progress", "summary.json"), """
                {
                  "elf": "MOCK_WIIU_UE3",
                  "measures": {
                    "complete_code_percent": 0.0,
                    "semantic_verified_functions": 0,
                    "total_functions": 93000,
                    "named_functions": 93000,
                    "total_code": 1887437,
                    "engine_quarantined_functions": 89400,
                    "engine_quarantined_code": 42362470
                  },
                  "categories": [
                    { "id": "game", "measures": { "matched_functions": 0, "total_functions": 3200, "total_code": 1887437 } },
                    { "id": "engine", "measures": { "total_functions": 89400, "total_code": 42362470 } },
                    { "id": "sce", "measures": { "total_functions": 400, "total_code": 209715 } }
                  ],
                  "authored_c": { "files": 0, "clean_files": 0, "lint_findings": 0, "unresolved_extern_unique": 0, "nul_corrupt_files": 0 },
                  "polish": { "gates_passed": 3, "gates_total": 5, "ptr_cast_helpers": 0, "oversized_files": 0 }
                }
                """);
            var wiiuMock = new GameCanvasSnapshot
            {
                PlatformId = PlatformIds.WiiU,
                Title = "MockWiiUE3Game",
                SemanticDir = Path.Combine(tempRoot, "semantic", "MockWiiUE3Game"),
                DecompDir = wiiuDecomp,
                TotalCodeBytes = 1887437,
                PrimaryPctLabel = "0.0%"
            };
            string wiiuDecompPrompt = BuildDecompPrompt(wiiuMock, hubRoot, toolchain, null);
            if (!wiiuDecompPrompt.Contains("1.8 MB / 42.4 MB", StringComparison.Ordinal)
                || !wiiuDecompPrompt.Contains("engine_quarantine.py", StringComparison.Ordinal)
                || !wiiuDecompPrompt.Contains("cpp_class_rebuilder.py", StringComparison.Ordinal)
                || !wiiuDecompPrompt.Contains("ppc_fnpack.py", StringComparison.Ordinal)
                || !wiiuDecompPrompt.Contains("wiiu_rpx_inspector.py", StringComparison.Ordinal)
                || !wiiuDecompPrompt.Contains("DT_HOOK", StringComparison.Ordinal)
                || !wiiuDecompPrompt.Contains("3-Tier Engine & Middleware Quarantine", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("FullRunPromptService Wii U / engine-quarantined Decomp prompt check failed.");
            }
            string wiiuFullPrompt = BuildFullRunPrompt(wiiuMock, hubRoot, toolchain, null);
            if (!wiiuFullPrompt.Contains("1.8 MB / 42.4 MB", StringComparison.Ordinal)
                || !wiiuFullPrompt.Contains("engine_quarantine.py", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("FullRunPromptService Wii U / engine-quarantined FullRun prompt check failed.");
            }
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }

        var bpMock = new BlueprintItem
        {
            Id = "modern-movement",
            Title = "Modern Movement",
            Category = "Controls",
            Platforms = ["all"],
            Genre = "1st & 3rd Person",
            DonorGame = "007 The World Is Not Enough",
            DonorPortRel = Path.Combine("pc port", "007 The World Is Not Enough"),
            Summary = "Unified modern MKB + Twin-Stick movement and camera controls.",
            FilePath = Path.Combine(hubRoot, "blueprints", "modern-movement.md"),
            Checklist = ["4-profile input layer", "Decoupled WASD / Left Stick strafe + Mouse / Right Stick look"],
            BodyMarkdown = "# Template Body\nApply controls and hooks cleanly."
        };
        string bpPrompt = BuildBlueprintApplyPrompt(bpMock, n64Mock, hubRoot, toolchain, "Use 80% ADS scale.");
        if (!bpPrompt.Contains("modern-movement", StringComparison.Ordinal)
            || !bpPrompt.Contains("SelfTest N64 Game", StringComparison.Ordinal)
            || !bpPrompt.Contains("4-profile input layer", StringComparison.Ordinal)
            || !bpPrompt.Contains("rdram + guest_addr", StringComparison.Ordinal)
            || !bpPrompt.Contains("guest_layout_gen.py", StringComparison.Ordinal)
            || !bpPrompt.Contains("verify_port.ps1", StringComparison.Ordinal)
            || !bpPrompt.Contains("Use 80% ADS scale.", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("FullRunPromptService Blueprint Apply prompt check failed.");
        }
    }

    public static string BuildBlueprintApplyPrompt(
        BlueprintItem blueprint,
        GameCanvasSnapshot? targetGame,
        string hubRoot,
        ToolchainManagerService toolchain,
        string? userLlmNotes = null,
        bool downloadToolsAsNeeded = true)
    {
        string kilnRoot = ResolveKilnRoot(hubRoot, toolchain);
        string targetTitle = targetGame is not null && !string.IsNullOrWhiteSpace(targetGame.Title)
            ? targetGame.Title.Trim()
            : "Selected Target Game";
        string platformId = targetGame is not null && !string.IsNullOrWhiteSpace(targetGame.PlatformId)
            ? targetGame.PlatformId.Trim().ToLowerInvariant()
            : (blueprint.Platforms.Count == 1 ? blueprint.Platforms[0].Trim().ToLowerInvariant() : "");
        string platformLabel = string.IsNullOrWhiteSpace(platformId) ? "MULTI / TARGET" : FormatPlatformLabel(platformId);

        var sb = new StringBuilder();
        sb.AppendLine($"# Apply Kiln Blueprint — {blueprint.Title} -> {targetTitle} ({platformLabel})");
        sb.AppendLine();
        sb.AppendLine($"Apply the reusable **{blueprint.Title}** (`{blueprint.Id}`) blueprint cleanly to `{targetTitle}`, adapting every symbol, struct, and hook to the target binary rather than copying foreign game addresses verbatim.");
        sb.AppendLine();

        sb.AppendLine("## Workspace & Blueprint Snapshot");
        string metaLine = $"- **Blueprint:** `{blueprint.Title}` (`{blueprint.Id}` | Console: {blueprint.PlatformsLabel}";
        if (!string.IsNullOrWhiteSpace(blueprint.Genre))
        {
            metaLine += $" | Type: {blueprint.Genre}";
        }
        if (!string.IsNullOrWhiteSpace(blueprint.Category))
        {
            metaLine += $" | {blueprint.Category}";
        }
        sb.AppendLine(metaLine + ")");
        sb.AppendLine($"- **Blueprint File:** `{blueprint.FilePath}`");
        if (!string.IsNullOrWhiteSpace(blueprint.DonorGame))
        {
            string donorPortPath = !string.IsNullOrWhiteSpace(blueprint.DonorPortRel)
                ? Path.GetFullPath(Path.Combine(kilnRoot, blueprint.DonorPortRel))
                : Path.Combine(kilnRoot, "pc port", blueprint.DonorGame);
            sb.AppendLine($"- **Donor Reference Port (READ-ONLY Pattern Reference — DO NOT MUTATE):** `{donorPortPath}`");
        }
        sb.AppendLine($"- **Kiln Root:** `{kilnRoot}`");
        sb.AppendLine($"- **Agent Entrypoint:** `{Path.Combine(kilnRoot, "FOR_AGENTS.md")}`");
        sb.AppendLine($"- **Workflow Guide:** `{Path.Combine(kilnRoot, "agent_docs", "PC_PORT_WORKFLOW.md")}`");
        sb.AppendLine($"- **Live State JSON:** `{Path.Combine(kilnRoot, "golem_context.json")}`");

        if (targetGame is not null)
        {
            string semanticDir = !string.IsNullOrWhiteSpace(targetGame.SemanticDir)
                ? targetGame.SemanticDir
                : Path.Combine(kilnRoot, "semantic", targetTitle);
            string pcPortDir = !string.IsNullOrWhiteSpace(targetGame.PcPortDir)
                ? targetGame.PcPortDir
                : Path.Combine(kilnRoot, "pc port", targetTitle);
            string mediaPath = !string.IsNullOrWhiteSpace(targetGame.RomFilePath)
                ? targetGame.RomFilePath
                : (!string.IsNullOrWhiteSpace(targetGame.PcInstallDir)
                    ? targetGame.PcInstallDir
                    : "(not linked yet — check golem_context.json)");

            sb.AppendLine($"- **Target Game:** `{targetTitle}` ({platformLabel})");
            sb.AppendLine($"- **Target Retail Media (READ-ONLY):** `{mediaPath}`");
            sb.AppendLine($"- **Target Semantic Decomp Dir:** `{semanticDir}` (Truth Oracle `{Path.Combine(semanticDir, "recomp")}` is strictly read-only)");
            sb.AppendLine($"- **Target PC Port Dir:** `{pcPortDir}`");
            sb.AppendLine($"- **Target Progress:** Decomp {DescribeCurrentDecompState(targetGame)} | PC Port {DescribeCurrentPortState(targetGame)}");
        }
        else
        {
            sb.AppendLine("- **Target Game:** *(No specific game pre-selected — inspect `projects[]` in `golem_context.json` or ask which target game under `semantic/` / `pc port/` to apply this blueprint to.)*");
        }
        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(platformId))
        {
            sb.AppendLine("## Live Kiln Toolkit Snapshot");
            AppendToolkitTable(sb, toolchain, kilnRoot, platformId, downloadToolsAsNeeded);
            sb.AppendLine();
            sb.AppendLine($"- **Platform Pipeline Note ({platformLabel}):** {GetPlatformPipelineHint(platformId)}");
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(userLlmNotes))
        {
            sb.AppendLine("## User Notes & Preferences");
            sb.AppendLine(userLlmNotes.Trim());
            sb.AppendLine();
        }

        if (blueprint.Checklist.Count > 0)
        {
            sb.AppendLine("## Blueprint Implementation Checklist");
            foreach (string item in blueprint.Checklist)
            {
                sb.AppendLine($"- [ ] {item}");
            }
            sb.AppendLine();
        }

        sb.AppendLine("## Blueprint Specification");
        if (!string.IsNullOrWhiteSpace(blueprint.BodyMarkdown))
        {
            sb.AppendLine(blueprint.BodyMarkdown.Trim());
        }
        else if (!string.IsNullOrWhiteSpace(blueprint.Summary))
        {
            sb.AppendLine(blueprint.Summary.Trim());
        }
        sb.AppendLine();

        sb.AppendLine("## Execution, Verification & Backport Rules");
        sb.AppendLine("1. **Trace Target Symbols First:** Inspect the target game's `semantic/<Game>/decomp/` (`include/`, `src/game/`, `config/symbol_addrs.txt`) and read-only `recomp/` to map every required symbol/offset cleanly before writing hooks.");
        sb.AppendLine("2. **64-Bit Host (`x64`) vs. 32-Bit Guest RDRAM Pointer Safety:** All Kiln console PC ports (`N64`, `PS1`, `PS2`) compile as **64-bit (`x64`)** executables running a **32-bit guest RDRAM** buffer. **NEVER cast `rdram + guest_addr` to a decomp C struct containing native `T *` pointer fields** — every field after a pointer shifts by `+4`/`+8+` bytes on x64 and corrupts RDRAM! Always use explicit 32-bit offsets (`READ32`/`WRITE32`, `u32` guest pointers, or `_Static_assert`-checked 32-bit `*_layouts.h` headers from `guest_layout_gen.py`), and run `tools/verify_port.ps1` after building.");
        sb.AppendLine("3. **Zero Donor Contamination:** Study donor files as architectural templates only; never modify files in the donor game folder or leave foreign game names/addresses in the target game.");
        sb.AppendLine("4. **Read-Only Media & Clean Staging:** Keep retail ROMs/ISOs (`roms/`), `reference_library/`, and Truth Oracles (`recomp/`) strictly read-only. Never ship retail media inside `releases/`.");
        sb.AppendLine("5. **Verify Live & Deterministically:** Build cleanly, add or update unit tests (such as `tests/test_controls.c`), run a live runtime verification / `--smoke-seconds` check inspecting logs/rendering/audio/input, and fix every defect before reporting done.");
        sb.AppendLine("6. **Living Decomp Backport:** Write newly confirmed globals, struct fields, and constants back into `semantic/<Game>/decomp/` and refresh `golem_context.json` (`Kiln.exe --status-json`).");

        return sb.ToString();
    }

    private static string DescribeCurrentDecompState(GameCanvasSnapshot snapshot)
    {
        if (snapshot.PipelineSteps.Count == 0)
        {
            return string.IsNullOrWhiteSpace(snapshot.PrimaryPctLabel) ? "0.0% (Not started)" : snapshot.PrimaryPctLabel;
        }
        string stages = string.Join(" / ", snapshot.PipelineSteps.Select(s => $"S{s.StepNumber}:{s.Percent:0}%"));
        return $"{snapshot.PrimaryPctLabel} ({stages})";
    }

    private static string DescribeCurrentPortState(GameCanvasSnapshot snapshot)
    {
        if (snapshot.PortReport is null)
        {
            return string.IsNullOrWhiteSpace(snapshot.SecondaryPctLabel) ? "0.0% (Not started)" : snapshot.SecondaryPctLabel;
        }
        return $"{snapshot.PortReport.PortPercent:0.0}% ({snapshot.PortReport.WiredCount}/{snapshot.PortReport.TotalCount} capabilities)";
    }

    private static void AppendPhase0ToolkitBlock(
        StringBuilder sb,
        string hubRoot,
        string platformId,
        string platformLabel,
        string title,
        string step1ReadLine,
        string step2InspectLine,
        string safeToWalkAwayQuote,
        bool downloadToolsAsNeeded)
    {
        string kilnExe = ResolveKilnExePath(hubRoot);
        string scopeArg = string.IsNullOrWhiteSpace(platformId) ? "shared" : platformId;

        sb.AppendLine("## Phase 0 — Mandatory Toolkit & Feasibility Appraisal (The ONLY Pause Gate)");
        sb.AppendLine("Before writing decompilation or port code:");
        sb.AppendLine($"1. {step1ReadLine}");
        sb.AppendLine($"2. {step2InspectLine}");
        if (downloadToolsAsNeeded)
        {
            sb.AppendLine("3. **On-Demand Toolchain Download (`Download tools as needed: Enabled`):**");
            sb.AppendLine("   - **Do NOT pause just because a Kiln-managed toolchain utility is `MISSING`.**");
            sb.AppendLine("   - Whenever any required tool for this platform is missing, run Kiln itself so Kiln downloads (via its multi-stream/mirror downloader), installs, and dependency-sorts the utilities into `toolchain/<scope>/<id>/` before starting:");
            sb.AppendLine("     ```powershell");
            sb.AppendLine($"     \"{kilnExe}\" --ensure-toolchain {scopeArg}");
            sb.AppendLine("     ```");
            sb.AppendLine($"     (Or `\"{kilnExe}\" --install-tool <toolId>` for a specific catalog entry.) Confirm `all_required_ready: true` (or that only expected manual/unsupported items remain) and **then** immediately proceed into Phase 1.");
            sb.AppendLine("4. **Decision Gate:**");
            sb.AppendLine("   - **IF Kiln's toolkit has everything needed** (already installed or installed via `--ensure-toolchain`):");
            sb.AppendLine($"     - Immediately report to the user: **{safeToWalkAwayQuote}**");
            sb.AppendLine("     - Proceed immediately into Phase 1 and Phase 2 without waiting for confirmation.");
            sb.AppendLine("   - **IF any non-auto-downloadable capability or retail media is genuinely missing, broken, or unsupported** (for example missing retail media, a failed download after retry, a manual `VisitAndImport` tool, or PS1 lacking an automated static recompiler):");
            sb.AppendLine("     - **PAUSE immediately** (the ONLY pause gate). State clearly which exact tool/file is missing and what to install/link in Kiln's **Toolchain** or **Workspace** tab.");
        }
        else
        {
            sb.AppendLine("3. **Decision Gate (`Download tools as needed: Disabled in Settings`):**");
            sb.AppendLine("   - Do **not** auto-download missing toolchain utilities.");
            sb.AppendLine("   - **IF Kiln's toolkit has everything needed** to finish autonomously:");
            sb.AppendLine($"     - Immediately report to the user: **{safeToWalkAwayQuote}**");
            sb.AppendLine("     - Proceed immediately into Phase 1 and Phase 2 without waiting for confirmation.");
            sb.AppendLine("   - **IF any critical tool or retail media is genuinely missing, broken, or unsupported**:");
            sb.AppendLine("     - **PAUSE immediately** (the ONLY pause gate). State clearly which exact tool/file is missing and ask the user to install/link it in Kiln's **Toolchain** or **Workspace** tab (or enable **Download tools as needed** in **Settings**).");
        }
        sb.AppendLine();
    }

    private static void AppendToolkitTable(
        StringBuilder sb,
        ToolchainManagerService toolchain,
        string hubRoot,
        string platformId,
        bool downloadToolsAsNeeded)
    {
        var scopes = new List<string> { "shared" };
        if (!string.IsNullOrWhiteSpace(platformId) && !string.Equals(platformId, "shared", StringComparison.OrdinalIgnoreCase))
        {
            scopes.Add(platformId);
        }

        var missingAuto = new List<string>();
        var missingManual = new List<string>();
        foreach (string scope in scopes)
        {
            foreach (ToolchainToolDef tool in toolchain.GetToolsForScope(scope))
            {
                ToolchainScanResult scan = toolchain.InspectTool(tool, hubRoot);
                string reqLabel = tool.IsOptional ? "Optional" : "Required";
                string statusText = scan.Status switch
                {
                    ToolchainStatus.Installed => "Installed",
                    ToolchainStatus.BundledReady => "BundledReady",
                    ToolchainStatus.DetectedExternal => "External",
                    _ => "MISSING"
                };
                if (scan.Status == ToolchainStatus.NotInstalled && !tool.IsOptional)
                {
                    if (ToolchainManagerService.IsAutoDownloadable(tool))
                    {
                        missingAuto.Add($"{tool.Id} ({scope})");
                    }
                    else
                    {
                        missingManual.Add($"{tool.Id} ({scope})");
                    }
                }
                string detail = !string.IsNullOrWhiteSpace(scan.ResolvedPath)
                    ? scan.ResolvedPath
                    : (scan.Note ?? "");
                sb.AppendLine($"- `{tool.Id}` [{scope} · {reqLabel}]: **{statusText}**" + (string.IsNullOrWhiteSpace(detail) ? "" : $" — `{detail}`"));
            }
        }

        sb.AppendLine(downloadToolsAsNeeded
            ? "- **Download Tools as Needed:** Enabled (default — use `Kiln.exe --ensure-toolchain` for missing Kiln-managed tools)."
            : "- **Download Tools as Needed:** Disabled in Settings (do not auto-download missing tools).");

        if (missingAuto.Count > 0 || missingManual.Count > 0)
        {
            var allMissing = missingAuto.Concat(missingManual).ToList();
            sb.AppendLine($"- **Detected Missing Required Tools:** {string.Join(", ", allMissing)}");
        }
        else
        {
            sb.AppendLine("- **Detected Missing Required Tools:** None in Kiln's managed registry (still verify target-specific tools in Phase 0).");
        }
    }

    private static string ResolveBlueprintsDir(string hubRoot)
    {
        string dir = BlueprintService.ResolveBlueprintsRoot(hubRoot);
        if (Directory.Exists(dir))
        {
            return dir;
        }
        string fallbackDir = new WorkspaceRegistryService().BlueprintsRoot;
        return Directory.Exists(fallbackDir) ? fallbackDir : dir;
    }

    private static void AppendPcPortPrerequisitesPhase(
        StringBuilder sb,
        string hubRoot,
        string platformId,
        string platformLabel,
        bool isFullRun)
    {
        string blueprintsDir = ResolveBlueprintsDir(hubRoot);
        List<BlueprintItem> prereqs = BlueprintService.GetPrerequisitesForPlatform(blueprintsDir, platformId);

        if (isFullRun)
        {
            if (string.Equals(platformId, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase))
            {
                sb.AppendLine("4. **PC Prerequisites (`blueprints/` Manual Trigger):** Native PC games do not use the console PC port pipeline; `PC` Prerequisite blueprints (`100% Portable PC Game`, etc.) are kicked off manually from the Blueprints / Mods workflow.");
                return;
            }

            sb.AppendLine($"4. **Final Step (Post-Vanilla Smoke Test) — Platform Prerequisite Blueprints ({platformLabel}):** After the clean vanilla 30-second smoke test passes, implement, verify, and re-smoke-test every matching `Prerequisite` blueprint (`All` + `{platformLabel}`) from `blueprints/`:");
            if (prereqs.Count == 0)
            {
                sb.AppendLine($"   - *(No `Prerequisite` blueprints matched `{platformId}` in `blueprints/`.)*");
            }
            else
            {
                foreach (BlueprintItem bp in prereqs)
                {
                    sb.AppendLine($"   - **{bp.Title}** (`{bp.Id}` · `{bp.PlatformsLabel}` · `blueprints/{bp.FileName}`): {bp.Summary}");
                }
            }
            return;
        }

        sb.AppendLine($"## Phase 3 — Final Step (Post-Vanilla Smoke Test): Platform Prerequisite Blueprints ({platformLabel})");
        if (string.Equals(platformId, PlatformIds.Pc, StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine("Native PC games do not use the automated console PC port pipeline. PC-specific `Prerequisite` blueprints (`100% Portable PC Game`, etc.) are triggered manually by the user via Blueprints / Mods; if modifying a PC game manually, consult those matching files directly.");
            if (prereqs.Count > 0)
            {
                sb.AppendLine();
                foreach (BlueprintItem bp in prereqs)
                {
                    sb.AppendLine($"- **{bp.Title}** (`{bp.Id}` · `{bp.PlatformsLabel}` · `blueprints/{bp.FileName}`): {bp.Summary}");
                }
            }
            sb.AppendLine();
            return;
        }

        sb.AppendLine($"**Mandatory Final Step Immediately After the Clean Vanilla 30-Second Smoke Test:** Every PC port created for `{platformLabel}` MUST implement and live-verify **all** blueprints in `blueprints/` tagged `genre: Prerequisite` whose `platforms` applies to `All` or `{platformLabel}` (always including N64 prerequisites on every N64 game, and **Mouse Menus** across every game).");
        sb.AppendLine("Complete every checklist item below, rebuild cleanly, and run a final post-prerequisite smoke verification before handing off:");
        sb.AppendLine();
        if (prereqs.Count == 0)
        {
            sb.AppendLine($"- *(No `Prerequisite` blueprints currently matched `{platformId}` in `blueprints/`.)*");
            sb.AppendLine();
            return;
        }

        foreach (BlueprintItem bp in prereqs)
        {
            sb.AppendLine($"### Prerequisite: {bp.Title} (`{bp.Id}` · `{bp.PlatformsLabel}` · `blueprints/{bp.FileName}`)");
            if (!string.IsNullOrWhiteSpace(bp.Summary))
            {
                sb.AppendLine($"{bp.Summary}");
            }
            if (bp.Checklist.Count > 0)
            {
                foreach (string item in bp.Checklist)
                {
                    sb.AppendLine($"- {item}");
                }
            }
            sb.AppendLine();
        }
    }

    private static string FormatPlatformLabel(string platformId) => platformId switch
    {
        PlatformIds.N64 => "N64",
        PlatformIds.Ps2 => "PS2",
        PlatformIds.Ps1 => "PS1",
        PlatformIds.Saturn => "SATURN",
        PlatformIds.Psp => "PSP",
        PlatformIds.PsVita => "PS VITA",
        PlatformIds.WiiU => "WII U",
        PlatformIds.Pc => "PC",
        _ => string.IsNullOrWhiteSpace(platformId) ? "UNKNOWN" : platformId.ToUpperInvariant()
    };

    private static string GetPlatformPipelineHint(string platformId) => platformId switch
    {
        PlatformIds.N64 => "N64 pipeline typically uses n64recomp + n64-intake (+ optional n64modernruntime/RT64 for ports) + shared LLVM-MinGW/CMake/Ninja/Python/m2c.",
        PlatformIds.Ps2 => "PS2 pipeline typically uses ps2recomp + ps2-chd + ps2-intake-macro + shared LLVM-MinGW/CMake/Ninja/Python/m2c + paraLLEl-GS/ico-audio port templates under pc port/.",
        PlatformIds.Ps1 => "PS1 currently has extraction/codex helpers (psxiso, ps1-intake-codex) + optional PsyCross for native PC ports, and may lack an automated static recompiler unless linked externally — appraise carefully in Phase 0 and pause if blocked.",
        PlatformIds.Psp => "PSP pipeline uses psp-intake (psp_umd_inspector.py), shared m2c (MIPS32R2 Allegrex), plus optional maxcso, portablekit, the-3rd-birthday-recomp, nakagawa-recomp, and ppsspp.",
        PlatformIds.PsVita => "PS Vita pipeline uses psvita-intake (psvita_pkg_inspector.py), engine-quarantine-suite (for 3-tier engine/SDK quarantine), plus optional project-nativ, vita-recomp-kit, and vita3k.",
        PlatformIds.WiiU => "Wii U pipeline uses wiiu-intake (wiiu_rpx_inspector.py), engine-quarantine-suite (engine_quarantine.py, cpp_class_rebuilder.py, ppc_fnpack.py), zarchive, decomp-toolkit (dtk), and static recompilers (devils-third-recomp/dt_recomp, xenonrecomp). Large multi-engine RPX binaries (e.g. UE3) quarantine stock engine/middleware first so semantic decomp targets only the ~1–3 MB studio gameplay slice instead of the full 30–50 MB binary.",
        PlatformIds.Pc => "PC pipeline uses Ghidra + OpenJDK headless lifting + pc-pipeline-scripts + shared LLVM-MinGW/CMake/Ninja (plus optional MinHook/DXVK/SDL2/QuickBMS as needed).",
        _ => "Inspect agent_docs/TOOLCHAIN_REFERENCE.md and confirm whether all required platform lifters and runtime backends are available."
    };
}
