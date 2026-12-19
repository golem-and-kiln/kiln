using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DecompObserver.Models;

namespace DecompObserver.Services;

/// <summary>
/// Read-only inspection engine that gathers architecture, metrics, progress, and documentation
/// about any reference decompilation or PC port directory without writing to it.
/// </summary>
public static class ReferenceAppraisalService
{
    private static readonly HashSet<string> SkipWalkDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".vscode", ".idea", "node_modules", "bin", "obj", "out",
        "__pycache__", ".venv", ".cache", "assets", "rom", "roms"
    };

    private static readonly HashSet<string> CExts = new(StringComparer.OrdinalIgnoreCase) { ".c" };
    private static readonly HashSet<string> CppExts = new(StringComparer.OrdinalIgnoreCase) { ".cpp", ".cc", ".cxx", ".mm" };
    private static readonly HashSet<string> HeaderExts = new(StringComparer.OrdinalIgnoreCase) { ".h", ".hpp", ".hh", ".hxx", ".inc" };
    private static readonly HashSet<string> AsmExts = new(StringComparer.OrdinalIgnoreCase) { ".s", ".asm", ".dsm", ".vsm" };
    private static readonly HashSet<string> ShaderExts = new(StringComparer.OrdinalIgnoreCase) { ".hlsl", ".glsl", ".slang", ".vert", ".frag", ".comp", ".fx", ".spv" };
    private static readonly HashSet<string> ScriptExts = new(StringComparer.OrdinalIgnoreCase) { ".py", ".sh", ".ps1", ".bat", ".cmd", ".cmake", ".ld" };
    private static readonly HashSet<string> DocExts = new(StringComparer.OrdinalIgnoreCase) { ".md", ".txt", ".rst" };

    private static readonly HashSet<string> NotableDocNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "README.md", "README.txt", "ROADMAP.md", "FUNCTION_INDEX.md", "GAME_DATA.md",
        "PORT.md", "RETAIL_BUGS.md", "CONTRIBUTING.md", "ARCHITECTURE.md",
        "CHANGELOG.md", "BUILDING.md", "PROGRESS.md", "SYMBOLS.md"
    };

    private static readonly string[] ExcludeExeSubstrs = ["test", "compiler", "tool", "glslang", "bench", "sampler", "replay", "a.exe"];

    private static readonly Regex StructDeclRegex = new(
        @"\b(?:typedef\s+struct(?:\s+[A-Za-z_][A-Za-z0-9_]*)?|struct\s+[A-Za-z_][A-Za-z0-9_]*)\s*\{",
        RegexOptions.Compiled);

    private static readonly Regex DiscIdRegex = new(
        @"\b(?:SLUS|SCUS|SCES|SLES|SCPS|SLPS|SIPS|PAPX)[-_ ]?\d{3}[._]?\d{2}\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CmakeTargetRegex = new(
        @"(?i)\badd_executable\s*\(\s*([A-Za-z0-9_.-]+)",
        RegexOptions.Compiled);

    public static ReferenceAppraisalReport Appraise(ReferenceLibraryEntry entry)
    {
        var report = new ReferenceAppraisalReport
        {
            Title = entry.Title,
            RawFolderName = string.IsNullOrWhiteSpace(entry.RawFolderName) ? entry.Title : entry.RawFolderName,
            Platform = entry.Platform,
            Category = entry.Category,
            MaterialType = entry.MaterialType,
            Path = entry.Path,
            UpstreamUrl = entry.UpstreamUrl,
            IsLinkedExternal = entry.IsLinkedExternal,
            IsMissing = entry.IsMissing || string.IsNullOrWhiteSpace(entry.Path) || !Directory.Exists(entry.Path)
        };

        if (report.IsMissing)
        {
            report.ReadmeSummary = "Referenced directory is currently missing or unplugged on disk.";
            return report;
        }

        string root = entry.Path;
        (string readmeSummary, string readmeCorpus) = ReadReadmeOverview(root);
        string cmakeText = ReadRootCmakeText(root);
        string corpusLower = $"{readmeCorpus}\n{cmakeText}".ToLowerInvariant();
        report.ReadmeSummary = !string.IsNullOrWhiteSpace(readmeSummary) ? readmeSummary : entry.Summary;

        var dirAccum = new Dictionary<string, DirAccumulator>(StringComparer.OrdinalIgnoreCase);
        var pathCorpus = new StringBuilder(4096);
        var exeNames = new List<string>();
        var notableDocs = new List<ReferenceDocEntry>();
        var seenDocPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        bool hasCmake = File.Exists(Path.Combine(root, "CMakeLists.txt"));
        bool hasNinja = File.Exists(Path.Combine(root, "build.ninja"));
        bool hasMake = File.Exists(Path.Combine(root, "Makefile")) || File.Exists(Path.Combine(root, "makefile"));
        bool hasBuildSh = File.Exists(Path.Combine(root, "build.sh"));
        bool hasSplat = Directory.EnumerateFiles(root, "*splat*.y*ml", SearchOption.TopDirectoryOnly).Any()
            || (Directory.Exists(Path.Combine(root, "config"))
                && Directory.EnumerateFiles(Path.Combine(root, "config"), "*.y*ml", SearchOption.TopDirectoryOnly).Any());
        bool hasObjdiff = File.Exists(Path.Combine(root, "objdiff.json"));
        bool hasLinkerScript = false;
        bool hasLdFiles = false;
        int structHeaderBudget = 600;

        WalkTree(root, (filePath, relPath, size) =>
        {
            report.TotalFileCount++;
            report.TotalSizeBytes += size;
            string ext = Path.GetExtension(filePath);
            string fileName = Path.GetFileName(filePath);
            string relNorm = relPath.Replace('\\', '/');
            if (pathCorpus.Length < 65536)
            {
                pathCorpus.Append(relNorm).Append('\n');
            }

            bool isCodeSource = false;
            if (CExts.Contains(ext))
            {
                report.CFileCount++;
                report.SourceFileCount++;
                isCodeSource = true;
            }
            else if (CppExts.Contains(ext))
            {
                report.CppFileCount++;
                report.SourceFileCount++;
                isCodeSource = true;
            }
            else if (HeaderExts.Contains(ext))
            {
                report.HeaderFileCount++;
                report.SourceFileCount++;
                isCodeSource = true;
                if (structHeaderBudget > 0 && (ext.Equals(".h", StringComparison.OrdinalIgnoreCase) || ext.Equals(".hpp", StringComparison.OrdinalIgnoreCase)))
                {
                    structHeaderBudget--;
                    report.StructCount += CountStructsBounded(filePath);
                }
            }
            else if (AsmExts.Contains(ext))
            {
                report.AsmFileCount++;
                report.SourceFileCount++;
                isCodeSource = true;
            }
            else if (ShaderExts.Contains(ext))
            {
                report.ShaderFileCount++;
                report.SourceFileCount++;
                isCodeSource = true;
            }
            else if (ScriptExts.Contains(ext))
            {
                report.ScriptFileCount++;
                if (ext.Equals(".ld", StringComparison.OrdinalIgnoreCase))
                {
                    hasLdFiles = true;
                    hasLinkerScript = true;
                }
            }
            else if (DocExts.Contains(ext))
            {
                report.DocFileCount++;
            }

            if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase))
            {
                string lowName = fileName.ToLowerInvariant();
                if (!ExcludeExeSubstrs.Any(s => lowName.Contains(s, StringComparison.Ordinal)) && !exeNames.Contains(fileName, StringComparer.OrdinalIgnoreCase))
                {
                    exeNames.Add(fileName);
                }
            }

            if (isCodeSource || DocExts.Contains(ext) || ScriptExts.Contains(ext))
            {
                string bucketKey = GetDirectoryBucket(relNorm);
                if (!string.IsNullOrEmpty(bucketKey))
                {
                    if (!dirAccum.TryGetValue(bucketKey, out DirAccumulator? acc))
                    {
                        acc = new DirAccumulator(bucketKey);
                        dirAccum[bucketKey] = acc;
                    }
                    acc.TotalFiles++;
                    acc.SizeBytes += size;
                    if (isCodeSource) acc.SourceFiles++;
                    if (CExts.Contains(ext)) acc.CFiles++;
                    else if (CppExts.Contains(ext)) acc.CppFiles++;
                    else if (HeaderExts.Contains(ext)) acc.HFiles++;
                    else if (AsmExts.Contains(ext)) acc.AsmFiles++;
                    else if (ShaderExts.Contains(ext)) acc.ShaderFiles++;
                }
            }

            if (DocExts.Contains(ext))
            {
                bool isTopNotable = !relNorm.Contains('/') && NotableDocNames.Contains(fileName);
                bool isDocsMd = relNorm.StartsWith("docs/", StringComparison.OrdinalIgnoreCase)
                    && relNorm.Count(c => c == '/') <= 2
                    && ext.Equals(".md", StringComparison.OrdinalIgnoreCase);
                if ((isTopNotable || isDocsMd) && seenDocPaths.Add(relNorm))
                {
                    notableDocs.Add(new ReferenceDocEntry(relNorm, size));
                }
            }
        });

        // Also check common build output dirs (non-recursively) for built PC port executables.
        if (entry.Category is "pc_port" or "mixed")
        {
            CollectBuiltExecutablesShallow(root, exeNames);
        }

        report.TopDirectories = dirAccum.Values
            .Where(d => d.SourceFiles > 0)
            .OrderByDescending(d => d.SourceFiles)
            .ThenByDescending(d => d.TotalFiles)
            .Take(10)
            .Select(d => new ReferenceDirectoryStat(d.Path, d.SourceFiles, d.TotalFiles, d.SizeBytes, d.FormatBreakdown()))
            .ToList();

        report.NotableDocs = notableDocs
            .OrderBy(d => NotableDocOrder(d.RelativePath))
            .ThenBy(d => d.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Take(12)
            .ToList();

        // Parse progress JSONs (decomp)
        TryParseDecompProgress(root, report);

        // Named symbol fallback from symbol_addrs.txt if JSON didn't provide it
        if (report.NamedSymbolCount == 0)
        {
            report.NamedSymbolCount = CountNamedSymbolsInConfigs(root);
        }

        // Build tools
        if (hasCmake) report.BuildTools.Add("CMake");
        if (hasNinja) report.BuildTools.Add("Ninja");
        if (hasMake) report.BuildTools.Add("Make");
        if (hasBuildSh) report.BuildTools.Add("build.sh");
        if (hasSplat) report.BuildTools.Add("splat");
        if (hasObjdiff) report.BuildTools.Add("objdiff");
        if (hasLinkerScript || hasLdFiles) report.BuildTools.Add("Linker scripts (.ld)");
        if (report.ScriptFileCount > 0 && Directory.Exists(Path.Combine(root, "tools")))
        {
            report.BuildTools.Add("Custom Python/Build tools");
        }

        string pathsLower = pathCorpus.ToString().ToLowerInvariant();
        DetectLibrariesAndRuntimes(root, corpusLower, pathsLower, report);
        DetectTargetVersions(root, corpusLower, report);

        if (entry.Category is "pc_port" or "mixed")
        {
            AppraisePcPortArchitecture(entry, root, corpusLower, pathsLower, cmakeText, exeNames, report);
        }

        return report;
    }

    private sealed class DirAccumulator(string path)
    {
        public string Path { get; } = path;
        public int SourceFiles { get; set; }
        public int TotalFiles { get; set; }
        public long SizeBytes { get; set; }
        public int CFiles { get; set; }
        public int CppFiles { get; set; }
        public int HFiles { get; set; }
        public int AsmFiles { get; set; }
        public int ShaderFiles { get; set; }

        public string FormatBreakdown()
        {
            var parts = new List<string>(5);
            if (CFiles > 0) parts.Add($"{CFiles} C");
            if (CppFiles > 0) parts.Add($"{CppFiles} C++");
            if (HFiles > 0) parts.Add($"{HFiles} H");
            if (AsmFiles > 0) parts.Add($"{AsmFiles} ASM");
            if (ShaderFiles > 0) parts.Add($"{ShaderFiles} Shader");
            return parts.Count > 0 ? string.Join(" · ", parts) : $"{TotalFiles} files";
        }
    }

    private static string GetDirectoryBucket(string relNorm)
    {
        int slash1 = relNorm.IndexOf('/');
        if (slash1 <= 0) return "";
        string seg1 = relNorm[..slash1];
        int slash2 = relNorm.IndexOf('/', slash1 + 1);
        if (slash2 > slash1)
        {
            // Promote 2-level buckets under code roots (e.g. src/game, ico2/common, port/gs)
            string seg2 = relNorm[(slash1 + 1)..slash2];
            if (seg1.Equals("src", StringComparison.OrdinalIgnoreCase)
                || seg1.Equals("ico2", StringComparison.OrdinalIgnoreCase)
                || seg1.Equals("port", StringComparison.OrdinalIgnoreCase)
                || seg1.Equals("include", StringComparison.OrdinalIgnoreCase)
                || seg1.Equals("sce", StringComparison.OrdinalIgnoreCase)
                || seg1.Equals("game", StringComparison.OrdinalIgnoreCase))
            {
                return $"{seg1}/{seg2}";
            }
        }
        return seg1;
    }

    private static int NotableDocOrder(string rel)
    {
        if (rel.Equals("README.md", StringComparison.OrdinalIgnoreCase)) return 0;
        if (rel.Equals("ARCHITECTURE.md", StringComparison.OrdinalIgnoreCase)) return 1;
        if (rel.Equals("ROADMAP.md", StringComparison.OrdinalIgnoreCase)) return 2;
        if (rel.Equals("PORT.md", StringComparison.OrdinalIgnoreCase)) return 3;
        if (rel.Equals("FUNCTION_INDEX.md", StringComparison.OrdinalIgnoreCase)) return 4;
        if (rel.Equals("GAME_DATA.md", StringComparison.OrdinalIgnoreCase)) return 5;
        return 10;
    }

    private static void WalkTree(string root, Action<string, string, long> onFile)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir))
                {
                    try
                    {
                        var fi = new FileInfo(file);
                        string rel = Path.GetRelativePath(root, file);
                        onFile(file, rel, fi.Length);
                    }
                    catch { }
                }

                foreach (string sub in Directory.EnumerateDirectories(dir))
                {
                    string name = Path.GetFileName(sub);
                    if (!SkipWalkDirs.Contains(name))
                    {
                        stack.Push(sub);
                    }
                }
            }
            catch { }
        }
    }

    private static int CountStructsBounded(string filePath)
    {
        try
        {
            var fi = new FileInfo(filePath);
            if (fi.Length > 262_144 || fi.Length == 0) return 0;
            string content = File.ReadAllText(filePath);
            return StructDeclRegex.Matches(content).Count;
        }
        catch
        {
            return 0;
        }
    }

    private static (string Summary, string Corpus) ReadReadmeOverview(string root)
    {
        foreach (string name in new[] { "README.md", "readme.md", "README.txt", "README" })
        {
            string path = Path.Combine(root, name);
            if (!File.Exists(path)) continue;
            try
            {
                var corpusSb = new StringBuilder();
                var summaryParts = new List<string>();
                bool collectingSummary = false;

                foreach (string raw in File.ReadLines(path).Take(160))
                {
                    if (corpusSb.Length < 12288) corpusSb.AppendLine(raw);

                    string t = raw.Trim();
                    if (string.IsNullOrWhiteSpace(t))
                    {
                        if (collectingSummary && summaryParts.Count > 0) break;
                        continue;
                    }

                    if (t.StartsWith("#", StringComparison.Ordinal)
                        || t.StartsWith("![", StringComparison.Ordinal)
                        || t.StartsWith("[![", StringComparison.Ordinal)
                        || t.StartsWith("<", StringComparison.Ordinal)
                        || t.StartsWith("---", StringComparison.Ordinal)
                        || t.StartsWith("```", StringComparison.Ordinal)
                        || t.StartsWith(">", StringComparison.Ordinal)
                        || t.StartsWith("|", StringComparison.Ordinal))
                    {
                        if (collectingSummary && summaryParts.Count > 0) break;
                        continue;
                    }

                    string clean = Regex.Replace(t, @"\[([^\]]+)\]\([^)]+\)", "$1");
                    clean = clean.Replace("`", "").Replace("**", "").Replace("*", "").Trim();
                    if (string.IsNullOrWhiteSpace(clean)) continue;

                    collectingSummary = true;
                    summaryParts.Add(clean);
                    if (summaryParts.Sum(p => p.Length) >= 280) break;
                }

                string joined = string.Join(" ", summaryParts).Trim();
                if (joined.Length > 320) joined = joined[..317].TrimEnd() + "...";
                return (joined, corpusSb.ToString());
            }
            catch { }
        }
        return ("", "");
    }

    private static string ReadRootCmakeText(string root)
    {
        string path = Path.Combine(root, "CMakeLists.txt");
        if (!File.Exists(path)) return "";
        try
        {
            string text = File.ReadAllText(path);
            return text.Length > 32768 ? text[..32768] : text;
        }
        catch
        {
            return "";
        }
    }

    public static (long Bytes, string SourceLabel)? TryGetQuickCodeBytes(string? rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
        {
            return null;
        }

        static long? ReadCodeBytesFromProgressJson(string filePath)
        {
            try
            {
                using var stream = File.OpenRead(filePath);
                using var doc = JsonDocument.Parse(stream);
                JsonElement root = doc.RootElement;
                if (root.TryGetProperty("measures", out JsonElement measures)
                    && TryGetLong(measures, "total_code") is > 0 and var totalCode)
                {
                    return totalCode;
                }
                if (root.TryGetProperty("totals", out JsonElement totals)
                    && TryGetLong(totals, "total_bytes") is > 0 and var totalBytes)
                {
                    return totalBytes;
                }
            }
            catch { }
            return null;
        }

        string kfSummary = Path.Combine(rootPath, "docs", "progress", "summary.json");
        if (File.Exists(kfSummary) && ReadCodeBytesFromProgressJson(kfSummary) is > 0 and var kfBytes)
        {
            return (kfBytes, "Reference decomp (docs/progress/summary.json)");
        }

        string rootProgress = Path.Combine(rootPath, "progress.json");
        if (File.Exists(rootProgress) && ReadCodeBytesFromProgressJson(rootProgress) is > 0 and var rootBytes)
        {
            return (rootBytes, "Reference decomp (progress.json)");
        }

        string docsDir = Path.Combine(rootPath, "docs");
        if (!Directory.Exists(docsDir))
        {
            return null;
        }

        foreach (string pref in new[] { "USA", "US", "NTSC-U", "EUR", "PAL", "JPN", "JP" })
        {
            string candidate = Path.Combine(docsDir, pref, "progress.json");
            if (File.Exists(candidate) && ReadCodeBytesFromProgressJson(candidate) is > 0 and var regBytes)
            {
                return (regBytes, $"Reference decomp (docs/{pref}/progress.json)");
            }
        }

        try
        {
            foreach (string sub in Directory.EnumerateDirectories(docsDir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                string candidate = Path.Combine(sub, "progress.json");
                if (File.Exists(candidate) && ReadCodeBytesFromProgressJson(candidate) is > 0 and var subBytes)
                {
                    return (subBytes, $"Reference decomp (docs/{Path.GetFileName(sub)}/progress.json)");
                }
            }
        }
        catch { }

        return null;
    }

    private static void TryParseDecompProgress(string root, ReferenceAppraisalReport report)
    {
        string kfSummary = Path.Combine(root, "docs", "progress", "summary.json");
        if (File.Exists(kfSummary) && TryParseSummaryProgressJson(kfSummary, report))
        {
            report.ProgressSourceLabel = "docs/progress/summary.json";
            report.HasProgressData = true;
            return;
        }

        // ICO schema v2: docs/<ver>/progress.json (prefer pal, then ntsc, then us, then first)
        string docsDir = Path.Combine(root, "docs");
        if (!Directory.Exists(docsDir)) return;

        string? chosen = null;
        string? chosenRel = null;
        foreach (string pref in new[] { "pal", "ntsc", "us", "usa" })
        {
            string candidate = Path.Combine(docsDir, pref, "progress.json");
            if (File.Exists(candidate))
            {
                chosen = candidate;
                chosenRel = $"docs/{pref}/progress.json";
                break;
            }
        }

        if (chosen is null)
        {
            try
            {
                foreach (string sub in Directory.EnumerateDirectories(docsDir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                {
                    string candidate = Path.Combine(sub, "progress.json");
                    if (File.Exists(candidate))
                    {
                        chosen = candidate;
                        chosenRel = $"docs/{Path.GetFileName(sub)}/progress.json";
                        break;
                    }
                }
            }
            catch { }
        }

        if (chosen is not null && TryParseVersionedProgressJson(chosen, report))
        {
            report.ProgressSourceLabel = chosenRel ?? "docs/progress.json";
            report.HasProgressData = true;
        }
    }

    private static bool TryParseSummaryProgressJson(string path, ReferenceAppraisalReport report)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var doc = JsonDocument.Parse(stream);
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("measures", out JsonElement measures)) return false;

            report.ProgressGeneratedDate = TryGetString(root, "generated");
            report.MatchedCodePercent = TryGetDouble(measures, "matched_code_percent");
            report.MatchedFunctions = TryGetInt(measures, "matched_functions");
            report.TotalFunctions = TryGetInt(measures, "total_functions");
            report.CompleteUnits = TryGetInt(measures, "complete_units");
            report.TotalUnits = TryGetInt(measures, "total_units");
            report.MatchedBytes = TryGetLong(measures, "matched_code");
            report.TotalBytes = TryGetLong(measures, "total_code");
            report.MatchedDataPercent = TryGetDouble(measures, "matched_data_percent");

            int? namedFuncs = TryGetInt(measures, "named_functions");
            if (namedFuncs.HasValue) report.NamedSymbolCount = namedFuncs.Value;

            if (root.TryGetProperty("categories", out JsonElement cats) && cats.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement cat in cats.EnumerateArray())
                {
                    string name = TryGetString(cat, "name") ?? TryGetString(cat, "id") ?? "Category";
                    if (!cat.TryGetProperty("measures", out JsonElement cm)) continue;
                    double pct = TryGetDouble(cm, "matched_code_percent") ?? 0.0;
                    int mf = TryGetInt(cm, "matched_functions") ?? 0;
                    int tf = TryGetInt(cm, "total_functions") ?? 0;
                    int cu = TryGetInt(cm, "complete_units") ?? 0;
                    int tu = TryGetInt(cm, "total_units") ?? 0;
                    long tb = TryGetLong(cm, "total_code") ?? 0;
                    string detail = tu > 0
                        ? $"{mf:N0}/{tf:N0} funcs · {cu:N0}/{tu:N0} units · {FormatBytes(tb)}"
                        : $"{mf:N0}/{tf:N0} funcs · {FormatBytes(tb)}";
                    report.ProgressCategories.Add(new ReferenceProgressBand(name, pct, detail));
                }
            }

            if (root.TryGetProperty("readability", out JsonElement readEl) && readEl.ValueKind == JsonValueKind.Object)
            {
                void AddRead(string jsonKey, string label)
                {
                    if (TryGetLong(readEl, jsonKey) is long v)
                    {
                        report.ReadabilityStats.Add(new ReferenceKeyValue(label, $"{v:N0}"));
                    }
                }
                AddRead("field_uses", "Typed Field Uses");
                AddRead("gotos", "Gotos");
                AddRead("fn_ptr_casts", "Fn Ptr Casts");
                AddRead("comment_unk_names", "Unresolved Comments");
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryParseVersionedProgressJson(string path, ReferenceAppraisalReport report)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var doc = JsonDocument.Parse(stream);
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("totals", out JsonElement totals)) return false;

            int? matchedFuncs = TryGetInt(totals, "matched_funcs");
            int? totalFuncs = TryGetInt(totals, "total_funcs");
            long? matchedBytes = TryGetLong(totals, "matched_bytes");
            long? totalBytes = TryGetLong(totals, "total_bytes");

            report.MatchedFunctions = matchedFuncs;
            report.TotalFunctions = totalFuncs;
            report.MatchedBytes = matchedBytes;
            report.TotalBytes = totalBytes;
            if (matchedBytes.HasValue && totalBytes is > 0)
            {
                report.MatchedCodePercent = Math.Round((matchedBytes.Value * 100.0) / totalBytes.Value, 2);
            }
            if (matchedFuncs.HasValue && report.NamedSymbolCount == 0)
            {
                report.NamedSymbolCount = matchedFuncs.Value;
            }

            if (totals.TryGetProperty("sections", out JsonElement secs) && secs.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty sec in secs.EnumerateObject())
                {
                    if (sec.Value.ValueKind == JsonValueKind.Array && sec.Value.GetArrayLength() >= 2)
                    {
                        long sm = sec.Value[0].TryGetInt64(out long a) ? a : 0;
                        long st = sec.Value[1].TryGetInt64(out long b) ? b : 0;
                        if (st > 0)
                        {
                            report.SectionBreakdown.Add(new ReferenceSectionStat(sec.Name, sm, st));
                        }
                    }
                }
            }

            if (root.TryGetProperty("programmers", out JsonElement progs) && progs.ValueKind == JsonValueKind.Array)
            {
                int totalTus = 0;
                var bands = new List<(long Bytes, ReferenceProgressBand Band)>();
                foreach (JsonElement prog in progs.EnumerateArray())
                {
                    string name = TryGetString(prog, "name") ?? "module";
                    int mf = TryGetInt(prog, "matched_funcs") ?? 0;
                    int tf = TryGetInt(prog, "total_funcs") ?? 0;
                    long mb = TryGetLong(prog, "matched_bytes") ?? 0;
                    long tb = TryGetLong(prog, "total_bytes") ?? 0;
                    int tuCount = 0;
                    if (prog.TryGetProperty("tus", out JsonElement tus) && tus.ValueKind == JsonValueKind.Array)
                    {
                        tuCount = tus.GetArrayLength();
                        totalTus += tuCount;
                    }
                    double pct = tb > 0 ? Math.Round((mb * 100.0) / tb, 2) : (tf > 0 ? Math.Round((mf * 100.0) / tf, 2) : 0.0);
                    string detail = tuCount > 0
                        ? $"{mf:N0}/{tf:N0} funcs · {tuCount:N0} TUs · {FormatBytes(tb)}"
                        : $"{mf:N0}/{tf:N0} funcs · {FormatBytes(tb)}";
                    bands.Add((tb, new ReferenceProgressBand(name, pct, detail)));
                }

                if (totalTus > 0)
                {
                    report.TotalUnits = totalTus;
                    report.CompleteUnits = totalTus;
                }

                report.ModuleBreakdown = bands
                    .OrderByDescending(b => b.Bytes)
                    .Take(12)
                    .Select(b => b.Band)
                    .ToList();
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static int CountNamedSymbolsInConfigs(string root)
    {
        int count = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<string>();
        foreach (string dir in new[] { root, Path.Combine(root, "config") })
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                candidates.AddRange(Directory.EnumerateFiles(dir, "*symbol*.txt", SearchOption.TopDirectoryOnly));
            }
            catch { }
        }

        foreach (string file in candidates.Distinct(StringComparer.OrdinalIgnoreCase).Take(6))
        {
            try
            {
                foreach (string raw in File.ReadLines(file))
                {
                    string t = raw.Trim();
                    if (t.Length == 0 || t.StartsWith("//", StringComparison.Ordinal) || t.StartsWith("#", StringComparison.Ordinal)) continue;
                    int eq = t.IndexOf('=');
                    if (eq <= 0) continue;
                    string symName = t[..eq].Trim();
                    if (!string.IsNullOrEmpty(symName) && seen.Add(symName)) count++;
                }
            }
            catch { }
        }
        return count;
    }

    private static void DetectLibrariesAndRuntimes(string root, string corpusLower, string pathsLower, ReferenceAppraisalReport report)
    {
        void AddLib(string label)
        {
            if (!report.DetectedLibraries.Contains(label, StringComparer.OrdinalIgnoreCase))
            {
                report.DetectedLibraries.Add(label);
            }
        }

        if (Directory.Exists(Path.Combine(root, "sce")) || Directory.Exists(Path.Combine(root, "src", "sce")) || pathsLower.Contains("libsce"))
            AddLib("Sony SCE SDK");
        if (report.AsmFileCount > 0 && pathsLower.Contains(".dsm"))
            AddLib("VU1 Microprograms (.dsm)");
        if (Directory.Exists(Path.Combine(root, "src", "libultra")) || corpusLower.Contains("libultra"))
            AddLib("N64 libultra");
        if (Directory.Exists(Path.Combine(root, "src", "psyq")) || corpusLower.Contains("psy-q") || corpusLower.Contains("psyq"))
            AddLib("PS1 Psy-Q");
        if (pathsLower.Contains("psycross") || corpusLower.Contains("psycross"))
            AddLib("PsyCross");
        if (pathsLower.Contains("rt64") || corpusLower.Contains("rt64"))
            AddLib("RT64");
        if (pathsLower.Contains("parallel-gs") || pathsLower.Contains("parallel_gs") || corpusLower.Contains("parallel-gs"))
            AddLib("paraLLEl-GS");
        if (pathsLower.Contains("imgui") || corpusLower.Contains("imgui"))
            AddLib("Dear ImGui");
        if (corpusLower.Contains("sdl3"))
            AddLib("SDL3");
        else if (pathsLower.Contains("sdl2") || corpusLower.Contains("sdl2") || corpusLower.Contains("find_package(sdl"))
            AddLib("SDL2");
        if (pathsLower.Contains("glfw") || corpusLower.Contains("glfw"))
            AddLib("GLFW");
        if (pathsLower.Contains("vulkan") || corpusLower.Contains("vulkan"))
            AddLib("Vulkan");
        if (corpusLower.Contains("direct3d") || corpusLower.Contains("d3d11") || corpusLower.Contains("d3d12"))
            AddLib("Direct3D");
        if (corpusLower.Contains("opengl") || pathsLower.Contains("glad"))
            AddLib("OpenGL");
        if (corpusLower.Contains("n64modernruntime") || pathsLower.Contains("ultramodern"))
            AddLib("N64ModernRuntime");
        if (pathsLower.Contains("minhook") || corpusLower.Contains("minhook"))
            AddLib("MinHook");
        if (corpusLower.Contains("miniaudio"))
            AddLib("miniaudio");
        if (corpusLower.Contains("openal"))
            AddLib("OpenAL");
    }

    private static void DetectTargetVersions(string root, string corpusLower, ReferenceAppraisalReport report)
    {
        var seenCanonical = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddTarget(string label)
        {
            if (string.IsNullOrWhiteSpace(label)) return;
            string canonical = Regex.Replace(label.Trim(), @"[-_.\s]", "");
            if (seenCanonical.Add(canonical))
            {
                report.TargetVersions.Add(label.Trim());
            }
        }

        string docsDir = Path.Combine(root, "docs");
        if (Directory.Exists(docsDir))
        {
            try
            {
                foreach (string sub in Directory.EnumerateDirectories(docsDir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                {
                    if (File.Exists(Path.Combine(sub, "progress.json")))
                    {
                        AddTarget(Path.GetFileName(sub).ToUpperInvariant());
                    }
                }
            }
            catch { }
        }

        string configDir = Path.Combine(root, "config");
        if (Directory.Exists(configDir))
        {
            try
            {
                foreach (string yml in Directory.EnumerateFiles(configDir, "*.y*ml", SearchOption.TopDirectoryOnly))
                {
                    string stem = Path.GetFileNameWithoutExtension(yml);
                    int dot = stem.IndexOf('.');
                    if (dot > 0 && dot < stem.Length - 1)
                    {
                        AddTarget(stem[(dot + 1)..].ToUpperInvariant());
                    }
                }

                string shaFile = Path.Combine(configDir, "sha1sums.txt");
                if (File.Exists(shaFile))
                {
                    foreach (Match m in DiscIdRegex.Matches(File.ReadAllText(shaFile)))
                    {
                        AddTarget(m.Value.ToUpperInvariant());
                    }
                }
            }
            catch { }
        }

        foreach (Match m in DiscIdRegex.Matches(corpusLower))
        {
            AddTarget(m.Value.ToUpperInvariant());
        }
    }

    private static void AppraisePcPortArchitecture(
        ReferenceLibraryEntry entry,
        string root,
        string corpusLower,
        string pathsLower,
        string cmakeText,
        List<string> exeNames,
        ReferenceAppraisalReport report)
    {
        bool looksLikeGolemPort = Directory.Exists(Path.Combine(root, "port", "platform"))
            || Directory.Exists(Path.Combine(root, "port", "overlay"))
            || Directory.Exists(Path.Combine(root, "port", "include"));

        if (looksLikeGolemPort)
        {
            report.PortAuditReport = entry.Platform switch
            {
                PlatformIds.Ps2 => PortBoilerplateAuditor.AuditPs2Port(entry.Title, root),
                PlatformIds.N64 => PortBoilerplateAuditor.AuditN64Port(entry.Title, root),
                PlatformIds.Ps1 => PortBoilerplateAuditor.AuditPs1Port(entry.Title, root),
                _ => PortBoilerplateAuditor.AuditPs2Port(entry.Title, root)
            };
        }

        void AddArch(string key, string val)
        {
            if (!string.IsNullOrWhiteSpace(val))
            {
                report.PortArchitectureHighlights.Add(new ReferenceKeyValue(key, val));
            }
        }

        // Renderer
        var renderers = new List<string>();
        if (pathsLower.Contains("parallel-gs") || pathsLower.Contains("parallel_gs") || corpusLower.Contains("parallel-gs")) renderers.Add("paraLLEl-GS");
        if (pathsLower.Contains("rt64") || corpusLower.Contains("rt64")) renderers.Add("RT64");
        if (pathsLower.Contains("psycross") || corpusLower.Contains("psycross")) renderers.Add("PsyCross");
        if (pathsLower.Contains("fast3d") || corpusLower.Contains("fast3d")) renderers.Add("Fast3D");
        if (pathsLower.Contains("present_vk") || corpusLower.Contains("vulkan")) renderers.Add("Vulkan");
        if (corpusLower.Contains("d3d12")) renderers.Add("Direct3D 12");
        else if (corpusLower.Contains("d3d11") || corpusLower.Contains("direct3d")) renderers.Add("Direct3D");
        if (corpusLower.Contains("opengl") || pathsLower.Contains("gl_")) renderers.Add("OpenGL");
        if (pathsLower.Contains("pcr.cpp")) renderers.Add("Hardware GS / PCR");
        AddArch("Renderer", renderers.Count > 0 ? string.Join(" · ", renderers.Distinct(StringComparer.OrdinalIgnoreCase)) : "Software / Unspecified");

        // Windowing / Platform
        var windowing = new List<string>();
        if (corpusLower.Contains("sdl3")) windowing.Add("SDL3");
        else if (corpusLower.Contains("sdl2") || pathsLower.Contains("sdl")) windowing.Add("SDL2");
        if (corpusLower.Contains("glfw") || pathsLower.Contains("glfw")) windowing.Add("GLFW");
        if (corpusLower.Contains("win32") || pathsLower.Contains("win32")) windowing.Add("Win32");
        if (windowing.Count > 0) AddArch("Window / HAL", string.Join(" · ", windowing));

        // Audio
        var audio = new List<string>();
        if (corpusLower.Contains("miniaudio")) audio.Add("miniaudio");
        if (corpusLower.Contains("openal")) audio.Add("OpenAL");
        if (corpusLower.Contains("wasapi")) audio.Add("WASAPI");
        if (corpusLower.Contains("xaudio2")) audio.Add("XAudio2");
        if (pathsLower.Contains("spu2") || pathsLower.Contains("libsd")) audio.Add("SPU2 / libsd HLE");
        if (pathsLower.Contains("audio.c") || pathsLower.Contains("audio.cpp") || corpusLower.Contains("sdl_audio")) audio.Add("SDL Audio");
        if (audio.Count > 0) AddArch("Audio Stack", string.Join(" · ", audio.Distinct(StringComparer.OrdinalIgnoreCase)));

        // Input
        var input = new List<string>();
        if (corpusLower.Contains("xinput")) input.Add("XInput");
        if (corpusLower.Contains("directinput") || corpusLower.Contains("dinput")) input.Add("DirectInput");
        if (corpusLower.Contains("gamecontroller") || pathsLower.Contains("controls.c")) input.Add("Gamepad / SDL Controller");
        if (input.Count > 0) AddArch("Input Stack", string.Join(" · ", input));

        // Overlay / UI
        if (pathsLower.Contains("imgui") || corpusLower.Contains("imgui"))
            AddArch("Overlay / UI", "Dear ImGui");
        else if (corpusLower.Contains("rmlui") || pathsLower.Contains("rmlui"))
            AddArch("Overlay / UI", "RmlUi");

        if (report.ShaderFileCount > 0)
        {
            AddArch("Shaders", $"{report.ShaderFileCount:N0} shader files");
        }

        // CMake targets
        if (!string.IsNullOrWhiteSpace(cmakeText))
        {
            List<string> targets = CmakeTargetRegex.Matches(cmakeText)
                .Select(m => m.Groups[1].Value)
                .Where(t => !string.IsNullOrWhiteSpace(t) && !t.StartsWith("$", StringComparison.Ordinal))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(4)
                .ToList();
            if (targets.Count > 0)
            {
                AddArch("CMake Targets", string.Join(", ", targets));
            }
        }

        if (exeNames.Count > 0)
        {
            AddArch("Built Binaries", string.Join(", ", exeNames.Take(4)));
        }
    }

    private static void CollectBuiltExecutablesShallow(string root, List<string> exeNames)
    {
        foreach (string dir in new[]
        {
            root,
            Path.Combine(root, "build"),
            Path.Combine(root, "build", "Release"),
            Path.Combine(root, "bin")
        })
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                foreach (string exe in Directory.EnumerateFiles(dir, "*.exe", SearchOption.TopDirectoryOnly))
                {
                    string name = Path.GetFileName(exe);
                    string low = name.ToLowerInvariant();
                    if (!ExcludeExeSubstrs.Any(s => low.Contains(s, StringComparison.Ordinal))
                        && !exeNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        exeNames.Add(name);
                    }
                }
            }
            catch { }
        }
    }

    private static string? TryGetString(JsonElement obj, string prop)
        => obj.TryGetProperty(prop, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? TryGetDouble(JsonElement obj, string prop)
        => obj.TryGetProperty(prop, out JsonElement v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d) ? d : null;

    private static int? TryGetInt(JsonElement obj, string prop)
        => obj.TryGetProperty(prop, out JsonElement v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i : null;

    private static long? TryGetLong(JsonElement obj, string prop)
        => obj.TryGetProperty(prop, out JsonElement v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long l) ? l : null;

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
        if (bytes >= 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        if (bytes >= 1024L) return $"{bytes / 1024.0:F0} KB";
        return $"{bytes} B";
    }
}
