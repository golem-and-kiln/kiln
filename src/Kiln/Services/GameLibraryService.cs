using System.Text.RegularExpressions;
using DecompObserver.Models;

namespace DecompObserver.Services;

public static class GameLibraryService
{
    private static readonly Regex ReferenceParenSuffixRegex = new(@"\s*\([^)]*\)\s*$", RegexOptions.Compiled);
    private static readonly Regex PcPortTitleSuffixRegex = new(@"\s+(?:PC\s+Port|PC|Port|Recompiled)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BracketGroupRegex = new(@"\s*\[([^\]]+)\]", RegexOptions.Compiled);
    private static readonly Regex ParenGroupRegex = new(@"\s*\(([^)]+)\)", RegexOptions.Compiled);
    private static readonly Regex MultiSpaceRegex = new(@"\s{2,}", RegexOptions.Compiled);

    private static readonly Regex RomBracketTagRegex = new(
        @"^(?:!|[abfhopt]\d+[A-Za-z]*|[abfhopt]|T[+-][A-Za-z].*|U|E|J|JP|W|UE|JU|JE|M\d+|S|C|BF|BIOS|Unl|PD|Proto.*|Beta.*|Alpha.*|Demo.*|Sample.*|NTSC.*|PAL.*|(?:SLUS|SCUS|SLES|SCES|SLPS|SCPS|SIPS|PAPX)[-_ ]?\d{3}[._]?\d{2}|Disc\s*\d+.*|Rev\s*.*|v[\d.]+.*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RomParenWholeRegex = new(
        @"^(?:T[+-][A-Za-z]{2,}\b.*|.*\bEn-Translation\b.*|.*\bEnglish\s+(?:Translation|Patch(?:ed)?|v[\d.]+)\b.*|.*\bFan\s*Translation\b.*|.*\b(?:Translated|Translation|Patched)\b.*|Rev\s*[A-Za-z0-9.]+|(?:v|ver\.?)\s*\d+(?:\.\d+)*[a-z]?|(?:Disc|Disk|CD|DVD)\s*\d+(?:\s*of\s*\d+)?|Side\s*[A-D1-4]|(?:Proto|Prototype|Beta|Alpha|Demo|Sample|Promo|Kiosk|Debug|Preview|Prerelease|Alt|Unl|Unlicensed|Rerelease|LodgeNet|Virtual Console|Switch Online|PSN|PS2 Classics)(?:\s*[\d.A-Za-z]+)?|M\d+|NTSC(?:-[UJ])?|PAL(?:-[A-Z])?|SECAM|(?:SLUS|SCUS|SLES|SCES|SLPS|SCPS|SIPS|PAPX)[-_ ]?\d{3}[._]?\d{2})$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> RomParenTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        // Region codes
        "U", "E", "J", "JP", "W", "A", "B", "C", "F", "G", "I", "K", "NL", "S", "SW", "UK",
        "PD", "Unl", "UE", "JU", "JE", "USA", "Europe", "Japan", "World", "Australia",
        "Brazil", "Canada", "China", "France", "Germany", "Italy", "Korea", "Netherlands",
        "Russia", "Spain", "Sweden", "Taiwan", "Asia", "Latin America", "Scandinavia",
        "Unknown", "NTSC", "NTSC-U", "NTSC-J", "PAL", "PAL-E",
        // Language codes & names
        "En", "Ja", "Jp", "Fr", "De", "Es", "It", "Nl", "Pt", "Sv", "No", "Da", "Fi",
        "Zh", "Ko", "Pl", "Ru", "Cs", "Hu", "El", "Tr", "Ar", "He", "Ca",
        "English", "Japanese", "French", "German", "Spanish", "Italian", "Dutch",
        "Portuguese", "Korean", "Chinese", "Russian", "Polish", "Eng", "En-Translation"
    };

    private static readonly HashSet<string> GenericPortFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "vanilla", "vanilla game", "modded", "modded game", "out", "port",
        "pc port", "pc_port", "build", "bin", "dist", "release", "game", "src"
    };

    public static string BuildGameKey(string rawTitle)
        => PublishSanitizerService.GetGameSlug(rawTitle);

    public static string CleanDisplayTitle(string? rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle)) return "";
        string original = rawTitle.Trim();
        string current = original;
        bool strippedAny = false;

        string afterBrackets = BracketGroupRegex.Replace(current, m =>
        {
            string inner = m.Groups[1].Value.Trim();
            if (RomBracketTagRegex.IsMatch(inner))
            {
                strippedAny = true;
                return "";
            }
            return m.Value;
        });
        current = afterBrackets;

        string afterParens = ParenGroupRegex.Replace(current, m =>
        {
            string inner = m.Groups[1].Value.Trim();
            if (IsRomMetadataParenTag(inner))
            {
                strippedAny = true;
                return "";
            }
            return m.Value;
        });
        current = afterParens;

        current = MultiSpaceRegex.Replace(current, " ");
        current = strippedAny ? current.Trim(' ', '-', ':') : current.Trim();
        return string.IsNullOrWhiteSpace(current) ? original : current;
    }

    private static bool IsRomMetadataParenTag(string inner)
    {
        if (string.IsNullOrWhiteSpace(inner)) return false;
        if (RomParenWholeRegex.IsMatch(inner)) return true;

        string[] tokens = inner.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0) return false;
        foreach (string token in tokens)
        {
            if (RomParenTokens.Contains(token) || RomParenWholeRegex.IsMatch(token))
            {
                continue;
            }
            return false;
        }
        return true;
    }

    public static List<UnifiedGameEntry> BuildUnifiedCatalog(
        IReadOnlyList<ResolvedProjectRecord> projects,
        IReadOnlyList<CommunityPortEntry> communityPorts,
        IReadOnlyList<ModProjectEntry> mods,
        GameMetadataService metadataService,
        IReadOnlyList<ReferenceLibraryEntry>? referenceEntries = null)
    {
        var byKey = new Dictionary<string, UnifiedGameEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (ResolvedProjectRecord proj in projects)
        {
            if (string.IsNullOrWhiteSpace(proj.Title)) continue;
            string key = BuildGameKey(proj.Title);
            if (!byKey.TryGetValue(key, out UnifiedGameEntry? existing))
            {
                existing = new UnifiedGameEntry
                {
                    GameKey = key,
                    RawTitle = proj.Title,
                    Platform = NormalizePlatformOrDefault(proj.Platform),
                    Project = proj,
                    Snapshot = proj.Snapshot
                };
                byKey[key] = existing;
            }
            else
            {
                existing.Project ??= proj;
                existing.Snapshot ??= proj.Snapshot;
            }
        }

        foreach (CommunityPortEntry port in communityPorts)
        {
            if (string.IsNullOrWhiteSpace(port.Title)) continue;
            UnifiedGameEntry? match = FindMatchByTitleOrCleanSlug(byKey, port.Title);
            if (match is not null)
            {
                match.CommunityPort ??= port;
            }
            else
            {
                string key = BuildGameKey(port.Title);
                byKey[key] = new UnifiedGameEntry
                {
                    GameKey = key,
                    RawTitle = port.Title,
                    Platform = NormalizePlatformOrDefault(port.Platform),
                    CommunityPort = port
                };
            }
        }

        foreach (ModProjectEntry mod in mods)
        {
            UnifiedGameEntry? match = null;
            if (!string.IsNullOrWhiteSpace(mod.CommunityPortId))
            {
                match = byKey.Values.FirstOrDefault(e =>
                    e.CommunityPort is not null
                    && string.Equals(e.CommunityPort.Id, mod.CommunityPortId, StringComparison.OrdinalIgnoreCase));
            }
            if (match is null && !string.IsNullOrWhiteSpace(mod.SourceProjectTitle))
            {
                match = FindMatchByTitleOrCleanSlug(byKey, mod.SourceProjectTitle);
            }
            if (match is null && !string.IsNullOrWhiteSpace(mod.Title))
            {
                match = FindMatchByTitleOrCleanSlug(byKey, mod.Title);
            }

            if (match is not null)
            {
                match.Mods.Add(mod);
            }
            else
            {
                string rawTitle = !string.IsNullOrWhiteSpace(mod.SourceProjectTitle)
                    ? mod.SourceProjectTitle
                    : (string.IsNullOrWhiteSpace(mod.Title) ? mod.Id : mod.Title);
                string key = BuildGameKey(rawTitle);
                if (!byKey.TryGetValue(key, out UnifiedGameEntry? entry))
                {
                    entry = new UnifiedGameEntry
                    {
                        GameKey = key,
                        RawTitle = rawTitle,
                        Platform = NormalizePlatformOrDefault(mod.Platform)
                    };
                    byKey[key] = entry;
                }
                entry.Mods.Add(mod);
            }
        }

        GameMetadataStore store = metadataService.LoadStore();
        foreach (UnifiedGameEntry entry in byKey.Values)
        {
            if (store.Games.TryGetValue(entry.GameKey, out GameMetadataRecord? rec))
            {
                entry.Metadata = rec;
                entry.CoverImagePath = metadataService.ResolveMediaPath(rec.CoverFileName);
                entry.HeroImagePath = metadataService.ResolveMediaPath(rec.HeroFileName);
            }
        }

        if (referenceEntries is not null)
        {
            foreach (ReferenceLibraryEntry refEntry in referenceEntries)
            {
                if (refEntry is null || refEntry.IsMissing)
                {
                    continue;
                }

                bool isLeakedSource = string.Equals(refEntry.MaterialType, "Leaked source code", StringComparison.OrdinalIgnoreCase);
                bool isByteMatch = refEntry.MaterialType.StartsWith("Byte-matching decompilation", StringComparison.OrdinalIgnoreCase);
                bool isPcPort = string.Equals(refEntry.Category, "pc_port", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(refEntry.MaterialType, "Native PC port", StringComparison.OrdinalIgnoreCase);

                if (!isLeakedSource && !isByteMatch && !isPcPort)
                {
                    continue;
                }

                string rawRefTitle = refEntry.Title ?? "";
                string baseTitle = ReferenceParenSuffixRegex.Replace(rawRefTitle, "").Trim();
                UnifiedGameEntry? match = !string.IsNullOrWhiteSpace(baseTitle)
                    ? FindMatchByTitleOrCleanSlug(byKey, baseTitle)
                    : null;
                match ??= FindMatchByTitleOrCleanSlug(byKey, rawRefTitle);
                if (match is null && isPcPort)
                {
                    string strippedPort = PcPortTitleSuffixRegex.Replace(
                        !string.IsNullOrWhiteSpace(baseTitle) ? baseTitle : rawRefTitle,
                        "").Trim();
                    if (!string.IsNullOrWhiteSpace(strippedPort))
                    {
                        match = FindMatchByTitleOrCleanSlug(byKey, strippedPort);
                    }
                }

                if (match is not null
                    && (string.Equals(refEntry.Platform, "multi", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(match.Platform, refEntry.Platform, StringComparison.OrdinalIgnoreCase)))
                {
                    if (isLeakedSource)
                    {
                        match.SourceLeakReference ??= refEntry;
                    }
                    if (isByteMatch)
                    {
                        match.ByteMatchReference ??= refEntry;
                    }
                    if (isPcPort)
                    {
                        match.PcPortReference ??= refEntry;
                    }
                }
            }
        }

        foreach (UnifiedGameEntry entry in byKey.Values)
        {
            if (!entry.IsNativePc && entry.Snapshot is null)
            {
                entry.ExternalPcPortName = ResolveExternalPcPortName(entry);
            }
        }

        return byKey.Values
            .OrderBy(e => e.DisplayTitle, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string? ResolveExternalPcPortName(UnifiedGameEntry entry)
    {
        if (entry.PcPortReference is { IsMissing: false } portRef && !string.IsNullOrWhiteSpace(portRef.Title))
        {
            return portRef.Title.Trim();
        }

        IEnumerable<ModProjectEntry> orderedMods = entry.Mods
            .OrderByDescending(m => string.Equals(m.Origin, ModOriginIds.ConsolePort, StringComparison.OrdinalIgnoreCase));

        foreach (ModProjectEntry mod in orderedMods)
        {
            string? candidateDir = !string.IsNullOrWhiteSpace(mod.PortSourcePath)
                ? mod.PortSourcePath
                : (string.Equals(mod.ModApproach, ModApproachIds.SourceFork, StringComparison.OrdinalIgnoreCase)
                    ? mod.VanillaPath
                    : null);
            if (string.IsNullOrWhiteSpace(candidateDir)) continue;

            string folderName = Path.GetFileName(candidateDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(folderName) || GenericPortFolderNames.Contains(folderName))
            {
                continue;
            }

            string? readmeHeading = TryReadShortReadmeHeading(candidateDir);
            if (!string.IsNullOrWhiteSpace(readmeHeading)
                && readmeHeading.Length <= 28
                && (string.Equals(readmeHeading, folderName, StringComparison.OrdinalIgnoreCase)
                    || !readmeHeading.Contains(' ', StringComparison.Ordinal)))
            {
                return readmeHeading;
            }

            return folderName;
        }

        if (entry.CommunityPort is not null && !string.IsNullOrWhiteSpace(entry.CommunityPort.Title))
        {
            return entry.CommunityPort.Title.Trim();
        }

        return null;
    }

    private static string? TryReadShortReadmeHeading(string dir)
    {
        try
        {
            string readmePath = Path.Combine(dir, "README.md");
            if (!File.Exists(readmePath)) return null;
            foreach (string rawLine in File.ReadLines(readmePath).Take(10))
            {
                string trimmed = rawLine.Trim();
                if (trimmed.StartsWith("# ", StringComparison.Ordinal))
                {
                    string heading = trimmed[2..].Trim();
                    return string.IsNullOrWhiteSpace(heading) ? null : heading;
                }
            }
        }
        catch
        {
        }
        return null;
    }

    private static UnifiedGameEntry? FindMatchByTitleOrCleanSlug(
        Dictionary<string, UnifiedGameEntry> byKey,
        string candidateTitle)
    {
        if (string.IsNullOrWhiteSpace(candidateTitle)) return null;

        string directSlug = BuildGameKey(candidateTitle);
        if (byKey.TryGetValue(directSlug, out UnifiedGameEntry? direct))
        {
            return direct;
        }

        string cleanCandidate = SteamGridDbService.CleanTitleForSearch(candidateTitle);
        string cleanCandidateSlug = BuildGameKey(cleanCandidate);

        foreach (UnifiedGameEntry entry in byKey.Values)
        {
            if (string.Equals(entry.RawTitle, candidateTitle, StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
            string cleanEntrySlug = BuildGameKey(SteamGridDbService.CleanTitleForSearch(entry.RawTitle));
            if (!string.IsNullOrWhiteSpace(cleanCandidateSlug)
                && string.Equals(cleanEntrySlug, cleanCandidateSlug, StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
        }

        return null;
    }

    private static string NormalizePlatformOrDefault(string? plat)
    {
        string norm = (plat ?? "").Trim().ToLowerInvariant();
        return string.IsNullOrWhiteSpace(norm) ? PlatformIds.Pc : norm;
    }

    public static string FormatPlatformShortBadge(string? platformId)
        => (platformId ?? "").Trim().ToLowerInvariant() switch
        {
            PlatformIds.N64 => "N64",
            PlatformIds.Ps1 => "PS1",
            PlatformIds.Ps2 => "PS2",
            PlatformIds.Saturn => "SATURN",
            PlatformIds.Psp => "PSP",
            PlatformIds.PsVita => "PS VITA",
            PlatformIds.WiiU => "WII U",
            PlatformIds.Pc => "PC",
            "xbox" => "XBOX",
            _ => string.IsNullOrWhiteSpace(platformId) ? "GAME" : platformId.Trim().ToUpperInvariant()
        };

    public static string FormatPlatformDisplayName(string? platformId)
        => (platformId ?? "").Trim().ToLowerInvariant() switch
        {
            PlatformIds.N64 => "Nintendo 64",
            PlatformIds.Ps1 => "PlayStation",
            PlatformIds.Ps2 => "PlayStation 2",
            PlatformIds.Saturn => "Sega Saturn",
            PlatformIds.Psp => "PlayStation Portable",
            PlatformIds.PsVita => "PlayStation Vita",
            PlatformIds.WiiU => "Wii U",
            PlatformIds.Pc => "PC",
            "xbox" => "Xbox",
            _ => string.IsNullOrWhiteSpace(platformId) ? "Unknown" : platformId.Trim().ToUpperInvariant()
        };

    public static string GetPlatformAccentHex(string? platformId)
        => (platformId ?? "").Trim().ToLowerInvariant() switch
        {
            PlatformIds.N64 => "#EF4444",
            PlatformIds.Ps2 => "#3B82F6",
            PlatformIds.Ps1 => "#94A3B8",
            PlatformIds.Saturn => "#F59E0B",
            PlatformIds.Psp => "#06B6D4",
            PlatformIds.PsVita => "#EC4899",
            PlatformIds.WiiU => "#0EA5E9",
            PlatformIds.Pc => "#22C55E",
            "xbox" => "#10B981",
            _ => "#38BDF8"
        };
}
