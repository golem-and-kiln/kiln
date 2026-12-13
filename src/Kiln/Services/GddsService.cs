using System.Text.RegularExpressions;

namespace DecompObserver.Services;

public sealed class GddsDocument
{
    public string Id { get; set; } = "";
    public string CallNumber { get; set; } = "";
    public string ShelfBand { get; set; } = "000";
    public string ShelfLabel { get; set; } = "000 · Catalog";
    public string PlatformId { get; set; } = "all";
    public string PlatformLabel { get; set; } = "All";
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public string RelativePath { get; set; } = "";
    public string FilePath { get; set; } = "";
    public string FileName { get; set; } = "";
    public long SizeBytes { get; set; }
    public string RawMarkdown { get; set; } = "";
    public List<string> Headings { get; set; } = [];
}

public static class GddsService
{
    private static readonly Regex LeadingCallNumRegex = new(@"^(\d{3})", RegexOptions.Compiled);
    private static readonly Regex StripTitlePrefixRegex = new(@"^\d{3}\s*[—–\-:]\s*", RegexOptions.Compiled);
    private static readonly Regex MarkdownLinkRegex = new(@"\[([^\]]+)\]\([^)]+\)", RegexOptions.Compiled);

    public static string ShelfBandLabel(string band) => band switch
    {
        "000" => "000 · Catalog",
        "100" => "100 · Hardware",
        "200" => "200 · SDKs & VMs",
        "300" => "300 · Engines & Porting",
        _     => "300 · Engines & Porting"
    };

    public static List<GddsDocument> ScanDocuments(string golemRoot)
    {
        var results = new List<GddsDocument>();
        if (string.IsNullOrWhiteSpace(golemRoot))
        {
            return results;
        }

        string agentDocsDir = Path.Combine(golemRoot, "agent_docs");
        if (!Directory.Exists(agentDocsDir))
        {
            return results;
        }

        string masterGdds = Path.Combine(agentDocsDir, "GDDS.md");
        if (File.Exists(masterGdds))
        {
            TryAddDocument(results, agentDocsDir, masterGdds, "all", "GDDS", "000", "gdds");
        }

        string extrasDir = Path.Combine(agentDocsDir, "extras");
        if (Directory.Exists(extrasDir))
        {
            foreach (string file in Directory.EnumerateFiles(extrasDir, "*.md", SearchOption.TopDirectoryOnly)
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                string fileName = Path.GetFileName(file);
                string plat = fileName.Contains("PS2", StringComparison.OrdinalIgnoreCase) ? "ps2" : "all";
                string callNum = plat == "ps2" ? "PS2" : "EXTRA";
                TryAddDocument(results, agentDocsDir, file, plat, callNum, "300");
            }

            string codexDir = Path.Combine(extrasDir, "codex");
            if (Directory.Exists(codexDir))
            {
                foreach (string file in Directory.EnumerateFiles(codexDir, "*.md", SearchOption.AllDirectories)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    string relToCodex = Path.GetRelativePath(codexDir, file).Replace('\\', '/');
                    string[] parts = relToCodex.Split('/', StringSplitOptions.RemoveEmptyEntries);
                    string platformId = parts.Length > 0 ? parts[0].Trim().ToLowerInvariant() : "all";
                    if (platformId is not ("n64" or "ps2" or "ps1" or "pc"))
                    {
                        platformId = "all";
                    }

                    string fileName = Path.GetFileNameWithoutExtension(file);
                    Match m = LeadingCallNumRegex.Match(fileName);
                    string callNumber = m.Success ? m.Groups[1].Value : platformId.ToUpperInvariant();

                    string shelfBand = "300";
                    if (m.Success)
                    {
                        char first = callNumber[0];
                        shelfBand = first switch
                        {
                            '0' => "000",
                            '1' => "100",
                            '2' => "200",
                            _   => "300"
                        };
                    }
                    else if (parts.Length > 1)
                    {
                        string folder = parts[1];
                        if (folder.StartsWith("000", StringComparison.Ordinal)) shelfBand = "000";
                        else if (folder.StartsWith("100", StringComparison.Ordinal)) shelfBand = "100";
                        else if (folder.StartsWith("200", StringComparison.Ordinal)) shelfBand = "200";
                        else shelfBand = "300";
                    }

                    TryAddDocument(results, agentDocsDir, file, platformId, callNumber, shelfBand);
                }
            }
        }

        return results
            .OrderByDescending(d => string.Equals(d.Id, "gdds", StringComparison.OrdinalIgnoreCase))
            .ThenBy(d => d.ShelfBand, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.CallNumber, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.PlatformLabel, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static bool MatchesPlatform(GddsDocument doc, string? platformFilter)
    {
        if (string.IsNullOrWhiteSpace(platformFilter) || string.Equals(platformFilter, "all", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (string.Equals(doc.PlatformId, "all", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return string.Equals(doc.PlatformId, platformFilter, StringComparison.OrdinalIgnoreCase);
    }

    public static void RunSelfTest(string golemRoot)
    {
        List<GddsDocument> docs = ScanDocuments(golemRoot);
        if (docs.Count < 10)
        {
            throw new InvalidOperationException($"GddsService expected at least 10 codex/GDDS docs, found {docs.Count}.");
        }
        if (!docs.Any(d => string.Equals(d.Id, "gdds", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("GddsService missing master GDDS.md entry.");
        }
        if (!docs.Any(d => string.Equals(d.CallNumber, "303", StringComparison.OrdinalIgnoreCase) && string.Equals(d.PlatformId, "n64", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("GddsService missing N64 call #303 entry.");
        }
        if (!docs.Any(d => string.Equals(d.PlatformId, "ps1", StringComparison.OrdinalIgnoreCase))
            || !docs.Any(d => string.Equals(d.PlatformId, "pc", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("GddsService missing PS1 or PC codex documents.");
        }
    }

    private static void TryAddDocument(
        List<GddsDocument> target,
        string agentDocsDir,
        string filePath,
        string platformId,
        string callNumber,
        string shelfBand,
        string? explicitId = null)
    {
        try
        {
            string raw = File.ReadAllText(filePath).Replace("\r\n", "\n");
            string relPath = Path.GetRelativePath(agentDocsDir, filePath).Replace('\\', '/');
            string id = !string.IsNullOrWhiteSpace(explicitId)
                ? explicitId
                : relPath.Replace(".md", "", StringComparison.OrdinalIgnoreCase).ToLowerInvariant();
            string title = ExtractTitle(raw, Path.GetFileNameWithoutExtension(filePath));
            string summary = ExtractSummary(raw);
            List<string> headings = ExtractHeadings(raw);
            var fi = new FileInfo(filePath);

            target.Add(new GddsDocument
            {
                Id = id,
                CallNumber = callNumber,
                ShelfBand = shelfBand,
                ShelfLabel = ShelfBandLabel(shelfBand),
                PlatformId = platformId,
                PlatformLabel = platformId == "all" ? "All" : platformId.ToUpperInvariant(),
                Title = title,
                Summary = summary,
                RelativePath = $"agent_docs/{relPath}",
                FilePath = Path.GetFullPath(filePath),
                FileName = Path.GetFileName(filePath),
                SizeBytes = fi.Exists ? fi.Length : 0,
                RawMarkdown = raw,
                Headings = headings
            });
        }
        catch
        {
        }
    }

    private static string ExtractTitle(string markdown, string fallbackStem)
    {
        foreach (string rawLine in markdown.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.StartsWith("# ", StringComparison.Ordinal))
            {
                string title = CleanInlineMarkdown(line[2..].Trim());
                title = StripTitlePrefixRegex.Replace(title, "").Trim();
                if (!string.IsNullOrWhiteSpace(title))
                {
                    return title;
                }
            }
        }
        return fallbackStem.Replace('_', ' ');
    }

    private static string ExtractSummary(string markdown)
    {
        foreach (string rawLine in markdown.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.StartsWith('>'))
            {
                string quote = line.TrimStart('>', ' ').Trim();
                if (quote.StartsWith("**Purpose:**", StringComparison.OrdinalIgnoreCase)
                    || quote.StartsWith("**Scope:**", StringComparison.OrdinalIgnoreCase))
                {
                    int colon = quote.IndexOf(':');
                    string cleaned = CleanInlineMarkdown(quote[(colon + 1)..].Trim().TrimStart('*').Trim());
                    if (!string.IsNullOrWhiteSpace(cleaned))
                    {
                        return cleaned;
                    }
                }
            }
        }

        bool inFence = false;
        foreach (string rawLine in markdown.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }
            if (inFence
                || string.IsNullOrWhiteSpace(line)
                || line.StartsWith('#')
                || line.StartsWith('>')
                || line.StartsWith('|')
                || line.StartsWith("---", StringComparison.Ordinal))
            {
                continue;
            }

            string cleaned = CleanInlineMarkdown(line.TrimStart('-', '*', ' ').Trim());
            if (!string.IsNullOrWhiteSpace(cleaned))
            {
                return cleaned;
            }
        }

        return "";
    }

    private static List<string> ExtractHeadings(string markdown)
    {
        var list = new List<string>();
        bool inFence = false;
        foreach (string rawLine in markdown.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }
            if (!inFence && line.StartsWith("## ", StringComparison.Ordinal))
            {
                string h = CleanInlineMarkdown(line[3..].Trim());
                if (!string.IsNullOrWhiteSpace(h))
                {
                    list.Add(h);
                }
            }
        }
        return list;
    }

    private static string CleanInlineMarkdown(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string stripped = MarkdownLinkRegex.Replace(text, "$1");
        stripped = stripped.Replace("**", "").Replace("`", "");
        return stripped.Trim();
    }
}
