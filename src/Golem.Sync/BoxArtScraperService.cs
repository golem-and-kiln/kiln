using System.Buffers.Binary;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Golem.Sync;

/// <summary>
/// Clean-room, keyless-by-default box-art scraper shared by Kiln and Golem.
/// Prioritizes vertical ~2:3 posters (explicit repo CoverUrl -> optional SteamGridDB 600x900 ->
/// keyless Lutris/IGDB 2x vertical cover -> keyless Steam 600x900 for PC -> aspect-ratio-scored
/// Libretro Thumbnails &amp; Wikipedia fallback).
/// </summary>
public static class BoxArtScraperService
{
    private const string SgdbBaseUrl = "https://www.steamgriddb.com/api/v2";
    private const double TargetPosterRatio = 2.0 / 3.0;

    private static readonly HttpClient Http = CreateHttpClient();

    private static readonly Regex MetadataSuffixRegex = new(
        @"\s*[\(\[](?:USA|U|E|J|JP|Europe|Japan|World|En(?:,[A-Za-z]{2})*|J,\s*En-Translation|English(?:\s+v[\d\.]+)?|Rev\s*\d+|v[\d\.]+|!|b\d+|h\d+|t\d+|Disc\s*\d+|Proto|Beta)[\)\]]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MultiSpaceRegex = new(@"\s{2,}", RegexOptions.Compiled);
    private static readonly Regex NonAlnumSpaceRegex = new(@"[^a-z0-9]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex IgdbLutrisCoverRegex = new(
        @"/igdb/cover_big/([A-Za-z0-9]+)\.(?:jpg|jpeg|png|webp)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] LutrisPenaltyMarkers =
    [
        "edition",
        "dead by daylight",
        "trainer",
        "hack",
        "demake",
        "soundtrack",
        "board game",
        "demo",
        "collection",
        "trilogy",
        "anthology",
        "remaster"
    ];

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Golem/1.0 (+https://github.com/Golem-and-Kiln/golem)");
        return client;
    }

    public static bool TryReadImageDimensions(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = 0;
        height = 0;

        // PNG signature + IHDR chunk
        if (bytes.Length >= 24
            && bytes[0] == 0x89 && bytes[1] == (byte)'P' && bytes[2] == (byte)'N' && bytes[3] == (byte)'G'
            && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
        {
            width = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(16, 4));
            height = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(20, 4));
            return width > 0 && height > 0;
        }

        // JPEG SOF0/SOF1/SOF2 markers
        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xD8)
        {
            int i = 2;
            while (i + 3 < bytes.Length)
            {
                if (bytes[i] != 0xFF) break;
                while (i < bytes.Length && bytes[i] == 0xFF) i++;
                if (i >= bytes.Length) break;

                byte marker = bytes[i++];
                if (marker is 0xD8 or 0xD9 or 0x01 || (marker >= 0xD0 && marker <= 0xD7))
                {
                    continue;
                }
                if (i + 1 >= bytes.Length) break;

                int segLen = (bytes[i] << 8) | bytes[i + 1];
                if (segLen < 2 || i + segLen > bytes.Length) break;

                if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7 or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF
                    && segLen >= 7
                    && i + 6 < bytes.Length)
                {
                    height = (bytes[i + 3] << 8) | bytes[i + 4];
                    width = (bytes[i + 5] << 8) | bytes[i + 6];
                    return width > 0 && height > 0;
                }

                i += segLen;
            }
            return false;
        }

        // WebP (RIFF....WEBP)
        if (bytes.Length >= 30
            && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
        {
            if (bytes[12] == (byte)'V' && bytes[13] == (byte)'P' && bytes[14] == (byte)'8' && bytes[15] == (byte)' ')
            {
                if (bytes[23] == 0x9D && bytes[24] == 0x01 && bytes[25] == 0x2A)
                {
                    width = (bytes[26] | (bytes[27] << 8)) & 0x3FFF;
                    height = (bytes[28] | (bytes[29] << 8)) & 0x3FFF;
                    return width > 0 && height > 0;
                }
            }
            else if (bytes[12] == (byte)'V' && bytes[13] == (byte)'P' && bytes[14] == (byte)'8' && bytes[15] == (byte)'L')
            {
                if (bytes[20] == 0x2F)
                {
                    uint bits = (uint)(bytes[21] | (bytes[22] << 8) | (bytes[23] << 16) | (bytes[24] << 24));
                    width = (int)(bits & 0x3FFF) + 1;
                    height = (int)((bits >> 14) & 0x3FFF) + 1;
                    return width > 0 && height > 0;
                }
            }
            else if (bytes[12] == (byte)'V' && bytes[13] == (byte)'P' && bytes[14] == (byte)'8' && bytes[15] == (byte)'X')
            {
                width = 1 + (bytes[24] | (bytes[25] << 8) | (bytes[26] << 16));
                height = 1 + (bytes[27] | (bytes[28] << 8) | (bytes[29] << 16));
                return width > 0 && height > 0;
            }
        }

        return false;
    }

    public static bool IsPortraitNearTwoByThree(int width, int height)
    {
        if (width <= 0 || height <= 0) return false;
        double ratio = width / (double)height;
        return ratio >= 0.55 && ratio <= 0.82;
    }

    public static double ScoreCoverCandidate(int width, int height, double sourceBonus = 0.0)
    {
        if (width <= 0 || height <= 0) return -100.0 + sourceBonus;

        double ratio = width / (double)height;
        double diff = Math.Abs(ratio - TargetPosterRatio);
        double score = 100.0 - (diff * 160.0);

        if (ratio > 0.98)
        {
            score -= 60.0; // Landscape cover (e.g. horizontal N64 box)
        }
        else if (ratio > 0.85)
        {
            score -= 35.0; // Square cover (e.g. PS1 jewel case)
        }

        if (width >= 400 && height >= 600)
        {
            score += 25.0;
        }
        else if (width >= 240 && height >= 340)
        {
            score += 12.0;
        }
        else if (width >= 150 && height >= 200)
        {
            score += 5.0;
        }

        return score + sourceBonus;
    }

    public static string UpgradeLutrisCoverUrl(string coverUrl)
    {
        if (string.IsNullOrWhiteSpace(coverUrl)) return coverUrl;
        Match m = IgdbLutrisCoverRegex.Match(coverUrl);
        if (m.Success)
        {
            return $"https://images.igdb.com/igdb/image/upload/t_cover_big_2x/{m.Groups[1].Value}.jpg";
        }
        return coverUrl;
    }

    public static string? PickBestLutrisCoverUrl(
        string json,
        string displayTitle,
        string? platform,
        string? releaseYear = null)
    {
        List<string> ordered = BuildLutrisCoverCandidates(json, displayTitle, platform, releaseYear);
        return ordered.Count > 0 ? ordered[0] : null;
    }

    public static List<string> BuildLutrisCoverCandidates(
        string json,
        string displayTitle,
        string? platform,
        string? releaseYear = null)
    {
        if (string.IsNullOrWhiteSpace(json) || string.IsNullOrWhiteSpace(displayTitle))
        {
            return [];
        }

        string normTarget = NormalizeForMatch(displayTitle);
        string strippedTarget = StripTitlePrefixes(normTarget);
        HashSet<string> targetTokens = TokenizeNormalized(strippedTarget);
        if (targetTokens.Count == 0)
        {
            targetTokens = TokenizeNormalized(normTarget);
        }
        if (targetTokens.Count == 0) return [];

        int? targetYear = int.TryParse((releaseYear ?? "").Trim(), out int parsedYr) && parsedYr > 1970
            ? parsedYr
            : null;
        string normPlat = (platform ?? "").Trim().ToLowerInvariant();

        string? bestRawUrl = null;
        double bestScore = double.NegativeInfinity;

        using JsonDocument doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("results", out JsonElement resultsEl) || resultsEl.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        foreach (JsonElement item in resultsEl.EnumerateArray())
        {
            string? coverUrl = item.TryGetProperty("coverart", out var cEl) ? cEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(coverUrl)) continue;

            string candName = item.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
            if (string.IsNullOrWhiteSpace(candName)) continue;

            string normCand = NormalizeForMatch(candName);
            string strippedCand = StripTitlePrefixes(normCand);
            HashSet<string> candTokens = TokenizeNormalized(strippedCand);
            if (candTokens.Count == 0) candTokens = TokenizeNormalized(normCand);

            double titleScore;
            if (string.Equals(normCand, normTarget, StringComparison.Ordinal))
            {
                titleScore = 120.0;
            }
            else if (string.Equals(strippedCand, strippedTarget, StringComparison.Ordinal))
            {
                titleScore = 100.0;
            }
            else
            {
                int shared = targetTokens.Count(t => candTokens.Contains(t));
                if (shared == 0) continue;

                if (shared == targetTokens.Count)
                {
                    int extra = Math.Max(0, candTokens.Count - shared);
                    titleScore = 65.0 - (extra * 8.0);
                }
                else
                {
                    double overlapRatio = shared / (double)Math.Max(targetTokens.Count, candTokens.Count);
                    if (overlapRatio < 0.6) continue;
                    titleScore = 40.0 * overlapRatio;
                }
            }

            foreach (string marker in LutrisPenaltyMarkers)
            {
                if (normCand.Contains(marker, StringComparison.Ordinal)
                    && !normTarget.Contains(marker, StringComparison.Ordinal))
                {
                    titleScore -= 90.0;
                }
            }

            if (titleScore < 25.0) continue;

            double totalScore = titleScore;

            if (!string.IsNullOrEmpty(normPlat)
                && item.TryGetProperty("platforms", out var platsEl)
                && platsEl.ValueKind == JsonValueKind.Array
                && platsEl.GetArrayLength() > 0)
            {
                bool matchedPlat = false;
                foreach (JsonElement pEl in platsEl.EnumerateArray())
                {
                    string pName = pEl.TryGetProperty("name", out var pnEl) ? (pnEl.GetString() ?? "").ToLowerInvariant() : "";
                    if (MatchesPlatformName(normPlat, pName))
                    {
                        matchedPlat = true;
                        break;
                    }
                }
                totalScore += matchedPlat ? 60.0 : -25.0;
            }

            if (targetYear.HasValue
                && item.TryGetProperty("year", out var yrEl)
                && yrEl.ValueKind == JsonValueKind.Number
                && yrEl.TryGetInt32(out int candYear))
            {
                int delta = Math.Abs(candYear - targetYear.Value);
                if (delta == 0) totalScore += 35.0;
                else if (delta == 1) totalScore += 15.0;
                else if (delta >= 5) totalScore -= 30.0;
            }

            if (totalScore >= 50.0 && totalScore > bestScore)
            {
                bestScore = totalScore;
                bestRawUrl = coverUrl.Trim();
            }
        }

        if (string.IsNullOrWhiteSpace(bestRawUrl)) return [];

        var urls = new List<string>();
        string upgraded = UpgradeLutrisCoverUrl(bestRawUrl);
        if (!string.Equals(upgraded, bestRawUrl, StringComparison.Ordinal))
        {
            urls.Add(upgraded);
        }
        urls.Add(bestRawUrl);
        return urls;
    }

    public static string? ResolveLibretroSystemRepo(string? platform, string? explicitSystem = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitSystem))
        {
            return explicitSystem.Trim();
        }

        return (platform ?? "").Trim().ToLowerInvariant() switch
        {
            "n64" => "Nintendo_-_Nintendo_64",
            "ps1" or "psx" => "Sony_-_PlayStation",
            "ps2" => "Sony_-_PlayStation_2",
            _ => null
        };
    }

    public static string BuildLibretroBoxartUrl(string systemRepo, string libretroName)
    {
        string cleanSys = Uri.EscapeDataString(systemRepo.Trim());
        string fileName = libretroName.Trim().EndsWith(".png", StringComparison.OrdinalIgnoreCase)
            ? libretroName.Trim()
            : $"{libretroName.Trim()}.png";
        return $"https://raw.githubusercontent.com/libretro-thumbnails/{cleanSys}/master/Named_Boxarts/{Uri.EscapeDataString(fileName)}";
    }

    public static List<string> BuildLibretroNameCandidates(
        string displayTitle,
        string? rawTitle = null,
        string? explicitLibretroName = null)
    {
        var candidates = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return;
            string clean = s.Trim();
            if (clean.Length > 0 && seen.Add(clean))
            {
                candidates.Add(clean);
            }
        }

        // 1. Exact deterministic name from golem_catalog.json comes first.
        Add(explicitLibretroName);

        // 2. Normalized Libretro naming (No-Intro replaces ':' with ' - ' or '_').
        string cleanTitle = StripRomTags(displayTitle);
        string libTitle = cleanTitle.Replace(": ", " - ", StringComparison.Ordinal).Replace(":", " - ", StringComparison.Ordinal);
        string underTitle = cleanTitle.Replace(": ", "_ ", StringComparison.Ordinal).Replace(":", "_", StringComparison.Ordinal);

        if (!string.IsNullOrWhiteSpace(rawTitle))
        {
            string cleanRaw = StripRomTags(rawTitle);
            if (!string.IsNullOrWhiteSpace(cleanRaw))
            {
                Add($"{cleanRaw} (USA)");
                Add($"{cleanRaw} (Europe)");
            }
        }

        if (!string.IsNullOrWhiteSpace(libTitle))
        {
            Add($"{libTitle} (USA)");
            Add($"{libTitle} (Europe)");
            Add($"{libTitle} (USA) (En,Fr,Es)");
            Add($"{libTitle} (Europe) (En,Fr,Es,It)");
            Add($"{libTitle} (USA, Europe)");
        }
        if (!string.IsNullOrWhiteSpace(underTitle) && !string.Equals(underTitle, libTitle, StringComparison.OrdinalIgnoreCase))
        {
            Add($"{underTitle} (USA)");
            Add($"{underTitle} (Europe)");
        }

        return candidates;
    }

    public static async Task<(byte[] Bytes, string Extension, string SourceLabel)?> TryFetchExplicitArtworkAsync(
        string? explicitUrl,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(explicitUrl)) return null;
        var img = await TryDownloadImageAsync(explicitUrl.Trim(), ct).ConfigureAwait(false);
        if (img is null) return null;
        return (img.Value.Bytes, img.Value.Extension, "Catalog Manifest");
    }

    public static async Task<(byte[] Bytes, string Extension, string SourceLabel)?> TryFetchCoverAsync(
        string platform,
        string displayTitle,
        string? rawTitle = null,
        string? libretroSystem = null,
        string? libretroName = null,
        string? wikipediaSlug = null,
        int? steamGridDbGameId = null,
        string? steamGridDbApiKey = null,
        string? releaseYear = null,
        string? explicitCoverUrl = null,
        CancellationToken ct = default)
    {
        string cleanSearchTitle = StripRomTags(displayTitle);
        if (string.IsNullOrWhiteSpace(cleanSearchTitle))
        {
            cleanSearchTitle = StripRomTags(rawTitle);
        }

        // Tier 0a: Explicit repo CoverUrl from golem_catalog.json.
        if (!string.IsNullOrWhiteSpace(explicitCoverUrl))
        {
            var explicitImg = await TryDownloadImageAsync(explicitCoverUrl.Trim(), ct).ConfigureAwait(false);
            if (explicitImg is not null)
            {
                return (explicitImg.Value.Bytes, explicitImg.Value.Extension, "Catalog Manifest");
            }
        }

        // Tier 0b (Optional Upgrade): SteamGridDB 2:3 vertical grid when API key is configured.
        if (!string.IsNullOrWhiteSpace(steamGridDbApiKey))
        {
            string cleanKey = steamGridDbApiKey.Trim();
            int resolvedSgdbId = steamGridDbGameId ?? 0;
            if (resolvedSgdbId <= 0 && !string.IsNullOrWhiteSpace(cleanSearchTitle))
            {
                resolvedSgdbId = await TrySearchSteamGridDbGameIdAsync(cleanKey, cleanSearchTitle, ct).ConfigureAwait(false);
            }
            if (resolvedSgdbId > 0)
            {
                var sgdbCover = await TryFetchSteamGridDbGridByIdAsync(cleanKey, resolvedSgdbId, ct).ConfigureAwait(false);
                if (sgdbCover is not null)
                {
                    return (sgdbCover.Value.Bytes, sgdbCover.Value.Extension, "SteamGridDB");
                }
            }
        }

        (byte[] Bytes, string Extension, string SourceLabel, double Score)? bestFallback = null;
        void ConsiderCandidate(byte[] bytes, string ext, string source, double bonus = 0.0)
        {
            double score = TryReadImageDimensions(bytes, out int w, out int h)
                ? ScoreCoverCandidate(w, h, bonus)
                : 10.0 + bonus;
            if (bestFallback is null || score > bestFallback.Value.Score)
            {
                bestFallback = (bytes, ext, source, score);
            }
        }

        // Tier 1 (Keyless Primary): Lutris public API -> IGDB 2x HD vertical cover.
        if (!string.IsNullOrWhiteSpace(cleanSearchTitle))
        {
            var lutrisImg = await TryFetchLutrisCoverAsync(cleanSearchTitle, platform, releaseYear, ct).ConfigureAwait(false);
            if (lutrisImg is not null)
            {
                if (TryReadImageDimensions(lutrisImg.Value.Bytes, out int lw, out int lh) && IsPortraitNearTwoByThree(lw, lh))
                {
                    return (lutrisImg.Value.Bytes, lutrisImg.Value.Extension, "IGDB / Lutris");
                }
                ConsiderCandidate(lutrisImg.Value.Bytes, lutrisImg.Value.Extension, "IGDB / Lutris", 15.0);
            }
        }

        // Tier 2 (Keyless PC): Steam Store library_600x900_2x.jpg / library_600x900.jpg.
        if (string.Equals(platform?.Trim(), "pc", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(cleanSearchTitle))
        {
            var steamImg = await TryFetchSteamLibraryCoverAsync(cleanSearchTitle, ct).ConfigureAwait(false);
            if (steamImg is not null)
            {
                if (TryReadImageDimensions(steamImg.Value.Bytes, out int sw, out int sh) && IsPortraitNearTwoByThree(sw, sh))
                {
                    return (steamImg.Value.Bytes, steamImg.Value.Extension, "Steam");
                }
                ConsiderCandidate(steamImg.Value.Bytes, steamImg.Value.Extension, "Steam", 12.0);
            }
        }

        // Tier 3 (Keyless Fallback, aspect-ratio scored): Libretro Thumbnails + Wikipedia.
        string? sysRepo = ResolveLibretroSystemRepo(platform, libretroSystem);
        if (!string.IsNullOrWhiteSpace(sysRepo))
        {
            foreach (string cand in BuildLibretroNameCandidates(displayTitle, rawTitle, libretroName))
            {
                ct.ThrowIfCancellationRequested();
                string url = BuildLibretroBoxartUrl(sysRepo, cand);
                var img = await TryDownloadImageAsync(url, ct).ConfigureAwait(false);
                if (img is not null)
                {
                    ConsiderCandidate(img.Value.Bytes, img.Value.Extension, "Libretro Thumbnails", 5.0);
                    if (TryReadImageDimensions(img.Value.Bytes, out int rw, out int rh) && IsPortraitNearTwoByThree(rw, rh))
                    {
                        return (img.Value.Bytes, img.Value.Extension, "Libretro Thumbnails");
                    }
                    break;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(wikipediaSlug))
        {
            var wikiImg = await TryFetchWikipediaCoverAsync(wikipediaSlug.Trim(), ct).ConfigureAwait(false);
            if (wikiImg is not null)
            {
                ConsiderCandidate(wikiImg.Value.Bytes, wikiImg.Value.Extension, "Wikipedia", 2.0);
            }
        }

        return bestFallback is not null
            ? (bestFallback.Value.Bytes, bestFallback.Value.Extension, bestFallback.Value.SourceLabel)
            : null;
    }

    private static async Task<(byte[] Bytes, string Extension)?> TryFetchLutrisCoverAsync(
        string cleanTitle,
        string platform,
        string? releaseYear,
        CancellationToken ct)
    {
        var queries = new List<string> { cleanTitle };
        string stripped = StripTitlePrefixes(cleanTitle);
        if (!string.IsNullOrWhiteSpace(stripped) && !string.Equals(stripped, cleanTitle, StringComparison.OrdinalIgnoreCase))
        {
            queries.Add(stripped);
        }

        foreach (string query in queries)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));

                string url = $"https://lutris.net/api/games?search={Uri.EscapeDataString(query)}";
                using HttpResponseMessage resp = await Http.GetAsync(url, timeoutCts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) continue;

                string json = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                List<string> candidates = BuildLutrisCoverCandidates(json, cleanTitle, platform, releaseYear);
                foreach (string coverUrl in candidates)
                {
                    var img = await TryDownloadImageAsync(coverUrl, ct).ConfigureAwait(false);
                    if (img is not null) return img;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
            }
        }

        return null;
    }

    private static async Task<(byte[] Bytes, string Extension)?> TryFetchSteamLibraryCoverAsync(
        string cleanTitle,
        CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(7));

            string searchUrl = $"https://store.steampowered.com/api/storesearch/?term={Uri.EscapeDataString(cleanTitle)}&l=english&cc=US";
            using HttpResponseMessage resp = await Http.GetAsync(searchUrl, timeoutCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            string json = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("items", out JsonElement itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            string normTarget = NormalizeForMatch(cleanTitle);
            foreach (JsonElement item in itemsEl.EnumerateArray())
            {
                int appId = item.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out int idVal) ? idVal : 0;
                string name = item.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                if (appId <= 0 || string.IsNullOrWhiteSpace(name)) continue;

                string normCand = NormalizeForMatch(name);
                if (!string.Equals(normCand, normTarget, StringComparison.Ordinal)) continue;

                foreach (string file in new[] { "library_600x900_2x.jpg", "library_600x900.jpg" })
                {
                    string artUrl = $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appId}/{file}";
                    var img = await TryDownloadImageAsync(artUrl, ct).ConfigureAwait(false);
                    if (img is not null) return img;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
        }

        return null;
    }

    private static async Task<int> TrySearchSteamGridDbGameIdAsync(
        string apiKey,
        string cleanTitle,
        CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{SgdbBaseUrl}/search/autocomplete/{Uri.EscapeDataString(cleanTitle)}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            using HttpResponseMessage resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return 0;

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out JsonElement dataEl) || dataEl.ValueKind != JsonValueKind.Array)
            {
                return 0;
            }

            string normTarget = NormalizeForMatch(cleanTitle);
            int fallbackId = 0;
            foreach (JsonElement item in dataEl.EnumerateArray())
            {
                int id = item.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out int idVal) ? idVal : 0;
                string name = item.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                if (id <= 0) continue;
                if (fallbackId == 0) fallbackId = id;
                if (string.Equals(NormalizeForMatch(name), normTarget, StringComparison.Ordinal))
                {
                    return id;
                }
            }
            return fallbackId;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return 0;
        }
    }

    private static async Task<(byte[] Bytes, string Extension)?> TryFetchSteamGridDbGridByIdAsync(
        string apiKey,
        int gameId,
        CancellationToken ct)
    {
        foreach (string querySuffix in new[]
                 {
                     "?dimensions=600x900&types=static&nsfw=false&humor=false",
                     "?dimensions=660x930,342x482&types=static&nsfw=false&humor=false",
                     "?nsfw=false&humor=false"
                 })
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{SgdbBaseUrl}/grids/game/{gameId}{querySuffix}");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                using HttpResponseMessage resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) continue;

                string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using JsonDocument doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("data", out JsonElement dataEl) || dataEl.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var ordered = new List<(string Url, double Score)>();
                foreach (JsonElement item in dataEl.EnumerateArray())
                {
                    string? url = item.TryGetProperty("url", out var uEl) ? uEl.GetString() : null;
                    if (string.IsNullOrWhiteSpace(url)) continue;
                    int w = item.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out int wv) ? wv : 0;
                    int h = item.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out int hv) ? hv : 0;
                    int sgdbScore = item.TryGetProperty("score", out var sEl) && sEl.TryGetInt32(out int sv) ? sv : 0;
                    ordered.Add((url, ScoreCoverCandidate(w, h, Math.Min(sgdbScore, 20) * 0.25)));
                }

                foreach (var entry in ordered.OrderByDescending(x => x.Score))
                {
                    var img = await TryDownloadImageAsync(entry.Url, ct).ConfigureAwait(false);
                    if (img is not null) return img;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
            }
        }
        return null;
    }

    private static async Task<(byte[] Bytes, string Extension)?> TryFetchWikipediaCoverAsync(
        string slug,
        CancellationToken ct)
    {
        try
        {
            string url = $"https://en.wikipedia.org/api/rest_v1/page/summary/{Uri.EscapeDataString(slug)}";
            using HttpResponseMessage resp = await Http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            string? imgUrl = null;
            if (root.TryGetProperty("originalimage", out var origEl) && origEl.TryGetProperty("source", out var osEl))
            {
                imgUrl = osEl.GetString();
            }
            if (string.IsNullOrWhiteSpace(imgUrl)
                && root.TryGetProperty("thumbnail", out var thEl)
                && thEl.TryGetProperty("source", out var tsEl))
            {
                imgUrl = tsEl.GetString();
            }
            if (string.IsNullOrWhiteSpace(imgUrl)) return null;

            return await TryDownloadImageAsync(imgUrl, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<(byte[] Bytes, string Extension)?> TryDownloadImageAsync(string url, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using HttpResponseMessage resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            string? mediaType = resp.Content.Headers.ContentType?.MediaType;
            if (!string.IsNullOrWhiteSpace(mediaType) && !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length < 1024) return null;

            string ext = mediaType?.ToLowerInvariant() switch
            {
                "image/jpeg" or "image/jpg" => ".jpg",
                "image/webp" => ".webp",
                _ => ".png"
            };
            if (ext == ".png" && (url.Contains(".jpg", StringComparison.OrdinalIgnoreCase) || url.Contains(".jpeg", StringComparison.OrdinalIgnoreCase)))
            {
                ext = ".jpg";
            }
            return (bytes, ext);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static bool MatchesPlatformName(string normPlat, string lutrisPlatLower)
    {
        if (string.IsNullOrWhiteSpace(lutrisPlatLower)) return false;
        return normPlat switch
        {
            "n64" => lutrisPlatLower.Contains("nintendo 64", StringComparison.Ordinal),
            "ps2" => lutrisPlatLower.Contains("playstation 2", StringComparison.Ordinal),
            "ps1" or "psx" => lutrisPlatLower.Contains("playstation", StringComparison.Ordinal)
                && !lutrisPlatLower.Contains("playstation 2", StringComparison.Ordinal)
                && !lutrisPlatLower.Contains("playstation 3", StringComparison.Ordinal)
                && !lutrisPlatLower.Contains("playstation 4", StringComparison.Ordinal)
                && !lutrisPlatLower.Contains("playstation 5", StringComparison.Ordinal)
                && !lutrisPlatLower.Contains("portable", StringComparison.Ordinal)
                && !lutrisPlatLower.Contains("psp", StringComparison.Ordinal)
                && !lutrisPlatLower.Contains("vita", StringComparison.Ordinal),
            "pc" => lutrisPlatLower.Contains("windows", StringComparison.Ordinal)
                || lutrisPlatLower.Contains("dos", StringComparison.Ordinal)
                || lutrisPlatLower.Contains("pc", StringComparison.Ordinal)
                || lutrisPlatLower.Contains("linux", StringComparison.Ordinal),
            _ => false
        };
    }

    private static string NormalizeForMatch(string? raw)
    {
        string stripped = StripRomTags(raw);
        if (string.IsNullOrWhiteSpace(stripped)) return "";
        string replaced = NonAlnumSpaceRegex.Replace(stripped.ToLowerInvariant(), " ");
        return MultiSpaceRegex.Replace(replaced, " ").Trim();
    }

    private static string StripTitlePrefixes(string normalized)
    {
        if (string.IsNullOrWhiteSpace(normalized)) return "";
        string s = normalized.Trim();
        if (s.StartsWith("james bond ", StringComparison.OrdinalIgnoreCase))
        {
            s = s["james bond ".Length..].TrimStart();
        }
        if (s.StartsWith("the ", StringComparison.OrdinalIgnoreCase))
        {
            s = s["the ".Length..].TrimStart();
        }
        return s;
    }

    private static HashSet<string> TokenizeNormalized(string normalized)
        => normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static string StripRomTags(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = MetadataSuffixRegex.Replace(raw.Trim(), "");
        return MultiSpaceRegex.Replace(s, " ").Trim(' ', '-', ':');
    }
}
