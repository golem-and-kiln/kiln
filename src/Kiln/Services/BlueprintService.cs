using System.Text;
using System.Text.RegularExpressions;
using DecompObserver.Models;

namespace DecompObserver.Services;

public static class BlueprintService
{
    private static readonly Regex ChecklistLineRegex = new(
        @"^\s*[-*]\s+(?:\[[ xX]?\]\s+)?(.+?)\s*$",
        RegexOptions.Compiled);

    public static string ResolveBlueprintsRoot(string golemRoot)
        => Path.Combine(golemRoot, "blueprints");

    public static List<BlueprintItem> ScanBlueprints(string blueprintsRoot)
    {
        var results = new List<BlueprintItem>();
        if (string.IsNullOrWhiteSpace(blueprintsRoot) || !Directory.Exists(blueprintsRoot))
        {
            return results;
        }

        foreach (string file in Directory.EnumerateFiles(blueprintsRoot, "*.md", SearchOption.TopDirectoryOnly))
        {
            string fileName = Path.GetFileName(file);
            if (string.Equals(fileName, "README.md", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                results.Add(ParseBlueprintFile(file));
            }
            catch
            {
            }
        }

        return results
            .OrderByDescending(b => string.Equals(b.Id, "modern-movement", StringComparison.OrdinalIgnoreCase))
            .ThenBy(b => b.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static BlueprintItem ParseBlueprintFile(string filePath)
    {
        string raw = File.ReadAllText(filePath, Encoding.UTF8);
        string normalized = raw.Replace("\r\n", "\n");
        string fileStem = Path.GetFileNameWithoutExtension(filePath);
        string updatedUtc = File.GetLastWriteTimeUtc(filePath).ToString("O");

        var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string body = normalized;

        if (normalized.StartsWith("---\n", StringComparison.Ordinal) || string.Equals(normalized, "---", StringComparison.Ordinal))
        {
            int endIdx = normalized.IndexOf("\n---\n", 3, StringComparison.Ordinal);
            int afterCloseLen = 5;
            if (endIdx < 0)
            {
                endIdx = normalized.IndexOf("\n---", 3, StringComparison.Ordinal);
                afterCloseLen = 4;
            }

            if (endIdx >= 4)
            {
                string fmBlock = normalized[4..endIdx];
                foreach (string rawLine in fmBlock.Split('\n'))
                {
                    string line = rawLine.Trim();
                    if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
                    {
                        continue;
                    }
                    int colon = line.IndexOf(':');
                    if (colon <= 0)
                    {
                        continue;
                    }
                    string k = line[..colon].Trim();
                    string v = StripQuotes(line[(colon + 1)..].Trim());
                    meta[k] = v;
                }

                int bodyStart = endIdx + afterCloseLen;
                body = bodyStart < normalized.Length ? normalized[bodyStart..].TrimStart('\n') : "";
            }
        }

        string id = meta.TryGetValue("id", out string? rawId) && !string.IsNullOrWhiteSpace(rawId)
            ? Slugify(rawId)
            : Slugify(fileStem);

        string title = meta.TryGetValue("title", out string? rawTitle) && !string.IsNullOrWhiteSpace(rawTitle)
            ? rawTitle
            : ExtractFirstHeading(body) ?? HumanizeSlug(fileStem);

        string category = meta.TryGetValue("category", out string? rawCat) && !string.IsNullOrWhiteSpace(rawCat)
            ? rawCat
            : "";

        List<string> platforms = meta.TryGetValue("platforms", out string? rawPlats)
            ? ParseTokenList(rawPlats, lowercase: true)
            : [];
        if (platforms.Count == 0 && meta.TryGetValue("platform", out string? singlePlat))
        {
            platforms = ParseTokenList(singlePlat, lowercase: true);
        }

        string genre = meta.TryGetValue("type", out string? rawType) && !string.IsNullOrWhiteSpace(rawType)
            ? rawType
            : (meta.TryGetValue("genre", out string? rawGenre) ? rawGenre : "");
        string donorGame = meta.TryGetValue("donor_game", out string? rawDonor) ? rawDonor : "";
        string donorPortRel = meta.TryGetValue("donor_port_rel", out string? rawDonorPort) ? rawDonorPort : "";
        bool isCustom = meta.TryGetValue("custom", out string? rawCustom)
            && string.Equals(rawCustom.Trim(), "true", StringComparison.OrdinalIgnoreCase);
        string summary = meta.TryGetValue("summary", out string? rawSummary) && !string.IsNullOrWhiteSpace(rawSummary)
            ? rawSummary
            : (isCustom ? "" : ExtractFirstParagraph(body));
        List<string> tags = meta.TryGetValue("tags", out string? rawTags)
            ? ParseTokenList(rawTags, lowercase: true)
            : [];

        List<string> checklist = isCustom ? [] : ExtractChecklist(body);
        string promptText = ExtractPromptText(body, isCustom);

        return new BlueprintItem
        {
            Id = id,
            Title = title,
            Category = category,
            Platforms = platforms,
            Genre = genre,
            DonorGame = donorGame,
            DonorPortRel = donorPortRel,
            Summary = summary,
            Tags = tags,
            Checklist = checklist,
            IsCustom = isCustom,
            PromptText = promptText,
            BodyMarkdown = body.Trim(),
            RawMarkdown = raw,
            FilePath = Path.GetFullPath(filePath),
            FileName = Path.GetFileName(filePath),
            UpdatedAtUtc = updatedUtc
        };
    }

    public static BlueprintItem CreateBlueprint(
        string blueprintsRoot,
        string title,
        IEnumerable<string> platforms,
        string genre,
        string category,
        string donorGame,
        string summary,
        string initialNotes)
    {
        if (string.IsNullOrWhiteSpace(blueprintsRoot))
        {
            throw new ArgumentException("Blueprints root cannot be empty.", nameof(blueprintsRoot));
        }

        string cleanTitle = string.IsNullOrWhiteSpace(title) ? "Untitled Blueprint" : title.Trim();
        string baseSlug = Slugify(cleanTitle);
        if (string.IsNullOrWhiteSpace(baseSlug))
        {
            baseSlug = "blueprint";
        }

        Directory.CreateDirectory(blueprintsRoot);

        string slug = baseSlug;
        string path = Path.Combine(blueprintsRoot, $"{slug}.md");
        int n = 2;
        while (File.Exists(path))
        {
            slug = $"{baseSlug}-{n++}";
            path = Path.Combine(blueprintsRoot, $"{slug}.md");
        }

        string cleanPrompt = (initialNotes ?? "").Replace("\r\n", "\n").Trim();
        string markdown = BuildBlueprintMarkdown(
            slug,
            cleanTitle,
            platforms,
            genre,
            category,
            donorGame,
            donorPortRel: "",
            summary,
            isCustom: true,
            bodyOrPrompt: cleanPrompt);

        WriteAtomicUtf8(path, markdown);
        return ParseBlueprintFile(path);
    }

    public static BlueprintItem UpdateBlueprint(
        string filePath,
        string title,
        IEnumerable<string> platforms,
        string genre,
        string summary,
        string promptOrBody)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("Blueprint file path cannot be empty.", nameof(filePath));
        }

        BlueprintItem existing = ParseBlueprintFile(filePath);
        string cleanTitle = string.IsNullOrWhiteSpace(title) ? existing.Title : title.Trim();
        string cleanBodyOrPrompt = (promptOrBody ?? "").Replace("\r\n", "\n").Trim();
        string markdown = BuildBlueprintMarkdown(
            existing.Id,
            cleanTitle,
            platforms,
            genre,
            existing.Category,
            existing.DonorGame,
            existing.DonorPortRel,
            summary,
            existing.IsCustom,
            cleanBodyOrPrompt);

        WriteAtomicUtf8(filePath, markdown);
        return ParseBlueprintFile(filePath);
    }

    private static string BuildBlueprintMarkdown(
        string id,
        string title,
        IEnumerable<string> platforms,
        string genre,
        string category,
        string donorGame,
        string donorPortRel,
        string summary,
        bool isCustom,
        string bodyOrPrompt)
    {
        List<string> normPlats = platforms
            .Select(p => (p ?? "").Trim().ToLowerInvariant())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        bool coversAll = normPlats.Count == 0
            || normPlats.Any(p => string.Equals(p, "all", StringComparison.OrdinalIgnoreCase))
            || (normPlats.Contains("n64") && normPlats.Contains("ps1") && normPlats.Contains("ps2") && normPlats.Contains("pc"));
        string platYaml = coversAll ? "all" : string.Join(", ", normPlats);
        string cleanCat = (category ?? "").Trim();
        string cleanGenre = string.IsNullOrWhiteSpace(genre) ? "General" : genre.Trim();
        string cleanDonor = (donorGame ?? "").Trim();
        string cleanDonorPort = (donorPortRel ?? "").Trim();
        string cleanSummary = (summary ?? "").Trim().Replace('\r', ' ').Replace('\n', ' ');

        var tags = new List<string>();
        tags.AddRange(coversAll ? ["all"] : normPlats);
        if (!string.IsNullOrWhiteSpace(cleanGenre))
        {
            tags.Add(Slugify(cleanGenre));
        }
        tags = tags.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.AppendLine($"id: {id}");
        sb.AppendLine($"title: {title}");
        if (!string.IsNullOrWhiteSpace(cleanCat))
        {
            sb.AppendLine($"category: {cleanCat}");
        }
        sb.AppendLine($"platforms: {platYaml}");
        sb.AppendLine($"genre: {cleanGenre}");
        if (!string.IsNullOrWhiteSpace(cleanDonor))
        {
            sb.AppendLine($"donor_game: {cleanDonor}");
        }
        if (!string.IsNullOrWhiteSpace(cleanDonorPort))
        {
            sb.AppendLine($"donor_port_rel: {cleanDonorPort}");
        }
        if (isCustom)
        {
            sb.AppendLine("custom: true");
        }
        if (!string.IsNullOrWhiteSpace(cleanSummary))
        {
            sb.AppendLine($"summary: {cleanSummary}");
        }
        if (tags.Count > 0)
        {
            sb.AppendLine($"tags: {string.Join(", ", tags)}");
        }
        sb.AppendLine("---");
        sb.AppendLine();

        if (isCustom)
        {
            sb.AppendLine($"# {title}");
            sb.AppendLine();
            sb.AppendLine("## Prompt");
            sb.AppendLine();
            if (!string.IsNullOrWhiteSpace(bodyOrPrompt))
            {
                sb.AppendLine(bodyOrPrompt);
            }
        }
        else if (!string.IsNullOrWhiteSpace(bodyOrPrompt))
        {
            sb.AppendLine(bodyOrPrompt);
        }
        else
        {
            sb.AppendLine($"# {title}");
        }

        return sb.ToString();
    }

    public static BlueprintItem SaveRawMarkdown(string filePath, string rawMarkdown)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("Blueprint file path cannot be empty.", nameof(filePath));
        }

        string normalized = (rawMarkdown ?? "").Replace("\r\n", "\n");
        if (!normalized.EndsWith('\n'))
        {
            normalized += "\n";
        }
        WriteAtomicUtf8(filePath, normalized);
        return ParseBlueprintFile(filePath);
    }

    public static bool DeleteBlueprint(string blueprintsRoot, string filePath)
    {
        if (string.IsNullOrWhiteSpace(blueprintsRoot) || string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }
        string rootFull = Path.GetFullPath(blueprintsRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        string fileFull = Path.GetFullPath(filePath);
        if (!fileFull.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) || !File.Exists(fileFull))
        {
            return false;
        }
        File.Delete(fileFull);
        return true;
    }

    public static bool IsPrerequisite(BlueprintItem item)
        => string.Equals(item.Genre.Trim(), "Prerequisite", StringComparison.OrdinalIgnoreCase);

    public static List<BlueprintItem> GetPrerequisitesForPlatform(string blueprintsRoot, string? platformId)
    {
        return ScanBlueprints(blueprintsRoot)
            .Where(b => IsPrerequisite(b) && MatchesPlatform(b, platformId))
            .OrderBy(b => b.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static bool MatchesPlatform(BlueprintItem item, string? platformFilter)
    {
        if (string.IsNullOrWhiteSpace(platformFilter) || string.Equals(platformFilter, "all", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (item.Platforms.Count == 0)
        {
            return true;
        }
        return item.Platforms.Any(p => string.Equals(p, platformFilter, StringComparison.OrdinalIgnoreCase)
            || string.Equals(p, "all", StringComparison.OrdinalIgnoreCase));
    }

    public static string Slugify(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string lower = raw.Trim().ToLowerInvariant();
        var sb = new StringBuilder(lower.Length);
        bool lastDash = false;
        foreach (char c in lower)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
                lastDash = false;
            }
            else if (!lastDash && sb.Length > 0)
            {
                sb.Append('-');
                lastDash = true;
            }
        }
        return sb.ToString().Trim('-');
    }

    public static void RunSelfTest()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"golem_bp_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            BlueprintItem created = CreateBlueprint(
                tempRoot,
                "Sample Racing Template",
                ["n64", "ps2"],
                "Racing",
                "Recomp Boilerplate",
                "Test Racer",
                "Analog trigger throttle + widescreen chase cam.",
                "Bind RT/LT throttle and brake\nFix 16:9 FOV scaling");

            if (!File.Exists(created.FilePath)
                || created.Id != "sample-racing-template"
                || !created.IsCustom
                || created.Checklist.Count != 0
                || !created.PromptText.Contains("Bind RT/LT throttle and brake", StringComparison.Ordinal)
                || !created.Platforms.Contains("n64")
                || !created.Platforms.Contains("ps2")
                || !MatchesPlatform(created, "n64")
                || MatchesPlatform(created, "ps1"))
            {
                throw new InvalidOperationException("BlueprintService Create/Parse self-test failed.");
            }

            List<BlueprintItem> scanned = ScanBlueprints(tempRoot);
            if (scanned.Count != 1 || scanned[0].Title != "Sample Racing Template")
            {
                throw new InvalidOperationException("BlueprintService ScanBlueprints self-test failed.");
            }

            BlueprintItem updated = UpdateBlueprint(
                created.FilePath,
                "Updated Racing Prompt",
                ["n64", "ps1", "ps2", "pc"],
                "Racing",
                "Updated summary",
                "Right trigger throttle, left trigger brake, native 16:9 FOV.");
            if (!updated.IsCustom
                || updated.Title != "Updated Racing Prompt"
                || updated.PlatformsLabel != "All"
                || !updated.PromptText.Contains("native 16:9 FOV", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("BlueprintService UpdateBlueprint self-test failed.");
            }

            string updatedRaw = updated.RawMarkdown + "\nKeep deadzone at 8%.\n";
            BlueprintItem edited = SaveRawMarkdown(created.FilePath, updatedRaw);
            if (!edited.PromptText.Contains("Keep deadzone at 8%.", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("BlueprintService SaveRawMarkdown self-test failed.");
            }

            if (!DeleteBlueprint(tempRoot, created.FilePath) || ScanBlueprints(tempRoot).Count != 0)
            {
                throw new InvalidOperationException("BlueprintService DeleteBlueprint self-test failed.");
            }

            // Verify Prerequisite platform filtering (All vs N64 vs PC)
            File.WriteAllText(Path.Combine(tempRoot, "all-prereq.md"), "---\nid: all-prereq\ntitle: All Prereq\nplatforms: n64, ps1, ps2, pc\ngenre: Prerequisite\n---\n\nAll prereq body.\n");
            File.WriteAllText(Path.Combine(tempRoot, "n64-prereq.md"), "---\nid: n64-prereq\ntitle: N64 Prereq\nplatforms: n64\ngenre: Prerequisite\n---\n\nN64 prereq body.\n");
            File.WriteAllText(Path.Combine(tempRoot, "pc-prereq.md"), "---\nid: pc-prereq\ntitle: PC Prereq\nplatforms: pc\ngenre: Prerequisite\n---\n\nPC prereq body.\n");
            File.WriteAllText(Path.Combine(tempRoot, "qol-only.md"), "---\nid: qol-only\ntitle: QoL Only\nplatforms: all\ngenre: QoL\n---\n\nQoL body.\n");

            List<BlueprintItem> n64Prereqs = GetPrerequisitesForPlatform(tempRoot, "n64");
            List<BlueprintItem> ps2Prereqs = GetPrerequisitesForPlatform(tempRoot, "ps2");
            List<BlueprintItem> pcPrereqs = GetPrerequisitesForPlatform(tempRoot, "pc");
            if (n64Prereqs.Count != 2
                || !n64Prereqs.Any(b => b.Id == "all-prereq")
                || !n64Prereqs.Any(b => b.Id == "n64-prereq")
                || ps2Prereqs.Count != 1
                || ps2Prereqs[0].Id != "all-prereq"
                || pcPrereqs.Count != 2
                || !pcPrereqs.Any(b => b.Id == "all-prereq")
                || !pcPrereqs.Any(b => b.Id == "pc-prereq"))
            {
                throw new InvalidOperationException("BlueprintService GetPrerequisitesForPlatform self-test failed.");
            }
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void WriteAtomicUtf8(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmp, path, overwrite: true);
    }

    private static string StripQuotes(string value)
    {
        if (value.Length >= 2
            && ((value.StartsWith('"') && value.EndsWith('"')) || (value.StartsWith('\'') && value.EndsWith('\''))))
        {
            return value[1..^1];
        }
        return value;
    }

    private static List<string> ParseTokenList(string raw, bool lowercase)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }
        string cleaned = raw.Trim().TrimStart('[').TrimEnd(']');
        return cleaned
            .Split([',', ';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => StripQuotes(s))
            .Select(s => lowercase ? s.ToLowerInvariant() : s)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string? ExtractFirstHeading(string markdown)
    {
        foreach (string line in markdown.Split('\n'))
        {
            string t = line.Trim();
            if (t.StartsWith("# ", StringComparison.Ordinal))
            {
                return t[2..].Trim();
            }
        }
        return null;
    }

    private static string ExtractFirstParagraph(string markdown)
    {
        var lines = new List<string>();
        foreach (string line in markdown.Split('\n'))
        {
            string t = line.Trim();
            if (t.StartsWith('#') || t.StartsWith('>') || t.StartsWith("---", StringComparison.Ordinal))
            {
                if (lines.Count > 0) break;
                continue;
            }
            if (string.IsNullOrWhiteSpace(t))
            {
                if (lines.Count > 0) break;
                continue;
            }
            lines.Add(t);
        }
        return string.Join(" ", lines);
    }

    private static List<string> ExtractChecklist(string markdown)
    {
        var items = new List<string>();
        bool inChecklistSection = false;

        foreach (string rawLine in markdown.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.StartsWith("---", StringComparison.Ordinal) || line.StartsWith("***", StringComparison.Ordinal))
            {
                continue;
            }
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                string heading = line[3..].Trim();
                inChecklistSection = heading.Contains("Checklist", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            bool isExplicitTask = line.StartsWith("- [ ]", StringComparison.Ordinal)
                || line.StartsWith("- [x]", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("* [ ]", StringComparison.Ordinal)
                || line.StartsWith("* [x]", StringComparison.OrdinalIgnoreCase);

            if (inChecklistSection || isExplicitTask)
            {
                Match m = ChecklistLineRegex.Match(line);
                if (m.Success)
                {
                    string item = m.Groups[1].Value.Trim();
                    if (!string.IsNullOrWhiteSpace(item))
                    {
                        items.Add(item);
                    }
                }
            }
        }

        return items;
    }

    private static string ExtractPromptText(string body, bool isCustom)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "";
        }

        string[] lines = body.Split('\n');
        var promptLines = new List<string>();
        bool foundPromptSection = false;
        bool inPromptSection = false;

        foreach (string rawLine in lines)
        {
            string trimmed = rawLine.Trim();
            if (trimmed.StartsWith("## ", StringComparison.Ordinal))
            {
                string heading = trimmed[3..].Trim();
                if (string.Equals(heading, "Prompt", StringComparison.OrdinalIgnoreCase))
                {
                    foundPromptSection = true;
                    inPromptSection = true;
                    continue;
                }
                if (inPromptSection)
                {
                    break;
                }
            }

            if (inPromptSection)
            {
                promptLines.Add(rawLine);
            }
        }

        if (foundPromptSection)
        {
            return string.Join("\n", promptLines).Trim();
        }

        if (!isCustom)
        {
            return body.Trim();
        }

        var fallbackLines = new List<string>();
        bool skippedTopHeading = false;
        foreach (string rawLine in lines)
        {
            string trimmed = rawLine.Trim();
            if (!skippedTopHeading && trimmed.StartsWith("# ", StringComparison.Ordinal))
            {
                skippedTopHeading = true;
                continue;
            }
            fallbackLines.Add(rawLine);
        }
        return string.Join("\n", fallbackLines).Trim();
    }

    private static string HumanizeSlug(string slug)
    {
        string[] parts = (slug ?? "").Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0
            ? "Untitled Blueprint"
            : string.Join(" ", parts.Select(p => char.ToUpperInvariant(p[0]) + (p.Length > 1 ? p[1..] : "")));
    }
}
