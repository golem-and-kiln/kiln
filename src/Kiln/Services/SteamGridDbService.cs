using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using DecompObserver.Models;

namespace DecompObserver.Services;

public sealed class SteamGridDbAuthException : Exception
{
    public SteamGridDbAuthException(string message) : base(message) { }
}

public static class SteamGridDbService
{
    private const string SgdbBaseUrl = "https://www.steamgriddb.com/api/v2";

    private static readonly HttpClient Http = CreateHttpClient();

    private static readonly Regex ParenRegionRegex = new(
        @"\s*[\(\[](?:USA|U|E|J|JP|Europe|Japan|World|En(?:,[A-Za-z]{2})*|J,\s*En-Translation|English(?:\s+v[\d\.]+)?|Rev\s*\d+|v[\d\.]+|!|b\d+|h\d+|t\d+|Disc\s*\d+|Proto|Beta)[\)\]]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TrailingBracketTagsRegex = new(
        @"(?:\s*\[[^\]]+\])+$",
        RegexOptions.Compiled);

    private static readonly Regex TrailingParenTagsRegex = new(
        @"(?:\s*\((?:USA|U|E|J|Europe|Japan|World|En[^)]*|English[^)]*|Rev[^)]*|Disc[^)]*)\))+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TrailingEeRegex = new(
        @"\s*(?:-\s*)?EE$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DashSeparatorRegex = new(@"\s+-\s+", RegexOptions.Compiled);
    private static readonly Regex MultiSpaceRegex = new(@"\s{2,}", RegexOptions.Compiled);
    private static readonly Regex TrailingParenDisambigRegex = new(@"\s*\([^)]*\)\s*$", RegexOptions.Compiled);
    private static readonly Regex NonAlnumTokenRegex = new(@"[^a-z0-9]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DeveloperExtractRegex = new(
        @"\bdeveloped (?:and published )?by\s+([A-Z][A-Za-z0-9&'.,\- ]{1,45}?)(?=\s+(?:and published|for |in \d{4}|on |\(|[.,;]))",
        RegexOptions.Compiled);

    private static readonly Regex Ps1ExtractRegex = new(
        @"\bplaystation(?!\s*[2345])\b|\bps1\b|\bpsx\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> LeadingArticleTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "a", "an"
    };

    private static readonly HashSet<string> SequelMarkerTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "2", "3", "4", "5", "6", "7", "8", "9", "10",
        "ii", "iii", "iv", "v", "vi", "vii", "viii", "ix", "x",
        "part", "episode"
    };

    private static readonly string[] RejectedWikiTitlePrefixes =
    [
        "list of ",
        "video games in ",
        "category:"
    ];

    private static readonly string[] RejectedWikiTitleMarkers =
    [
        "(video game series)",
        "(series)",
        "(franchise)",
        "(disambiguation)",
        "(film)",
        "(soundtrack)",
        "(novel)",
        "(character)",
        "(album)",
        "(band)"
    ];

    private static readonly string[] GameContextKeywords =
    [
        "video game",
        "developed by",
        "published by",
        "first-person shooter",
        "third-person shooter",
        "action-adventure",
        "survival horror",
        "role-playing",
        "playstation",
        "nintendo",
        "microsoft windows",
        "xbox",
        "game"
    ];

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(18)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Golem/1.0 (+https://github.com/sheeshfr-utilities/Golem)");
        return client;
    }

    public static string CleanTitleForSearch(string? rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle)) return "";
        string s = rawTitle.Trim();
        s = TrailingBracketTagsRegex.Replace(s, "");
        s = ParenRegionRegex.Replace(s, "");
        s = TrailingParenTagsRegex.Replace(s, "");
        s = TrailingEeRegex.Replace(s, "");
        s = DashSeparatorRegex.Replace(s, ": ");
        s = MultiSpaceRegex.Replace(s, " ").Trim(' ', '-', ':');
        return s;
    }

    public static async Task<List<SteamGridDbGameCandidate>> SearchGamesAsync(
        string apiKey,
        string query,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        string url = $"{SgdbBaseUrl}/search/autocomplete/{Uri.EscapeDataString(query.Trim())}";
        using JsonDocument doc = await SendSgdbGetJsonAsync(apiKey, url, ct).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("data", out JsonElement dataEl) || dataEl.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var results = new List<SteamGridDbGameCandidate>();
        foreach (JsonElement item in dataEl.EnumerateArray())
        {
            int id = item.TryGetProperty("id", out JsonElement idEl) && idEl.TryGetInt32(out int idVal) ? idVal : 0;
            string name = item.TryGetProperty("name", out JsonElement nameEl) ? (nameEl.GetString() ?? "") : "";
            if (id <= 0 || string.IsNullOrWhiteSpace(name)) continue;

            long? releaseUnix = item.TryGetProperty("release_date", out JsonElement rdEl) && rdEl.ValueKind == JsonValueKind.Number
                ? rdEl.GetInt64()
                : null;
            bool verified = item.TryGetProperty("verified", out JsonElement verEl) && verEl.ValueKind == JsonValueKind.True;
            var types = new List<string>();
            if (item.TryGetProperty("types", out JsonElement typesEl) && typesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement t in typesEl.EnumerateArray())
                {
                    if (t.ValueKind == JsonValueKind.String && t.GetString() is string ts)
                    {
                        types.Add(ts);
                    }
                }
            }
            results.Add(new SteamGridDbGameCandidate(id, name, releaseUnix, verified, types));
        }

        return results;
    }

    public static async Task<SteamGridDbGameCandidate?> GetGameByIdAsync(
        string apiKey,
        int gameId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey) || gameId <= 0) return null;

        string url = $"{SgdbBaseUrl}/games/id/{gameId}";
        using JsonDocument doc = await SendSgdbGetJsonAsync(apiKey, url, ct).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("data", out JsonElement item) || item.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        int id = item.TryGetProperty("id", out JsonElement idEl) && idEl.TryGetInt32(out int idVal) ? idVal : gameId;
        string name = item.TryGetProperty("name", out JsonElement nameEl) ? (nameEl.GetString() ?? "") : "";
        long? releaseUnix = item.TryGetProperty("release_date", out JsonElement rdEl) && rdEl.ValueKind == JsonValueKind.Number
            ? rdEl.GetInt64()
            : null;
        bool verified = item.TryGetProperty("verified", out JsonElement verEl) && verEl.ValueKind == JsonValueKind.True;
        var types = new List<string>();
        if (item.TryGetProperty("types", out JsonElement typesEl) && typesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement t in typesEl.EnumerateArray())
            {
                if (t.ValueKind == JsonValueKind.String && t.GetString() is string ts)
                {
                    types.Add(ts);
                }
            }
        }
        return new SteamGridDbGameCandidate(id, name, releaseUnix, verified, types);
    }

    public static async Task<List<SteamGridDbArtworkItem>> GetGridsForGameAsync(
        string apiKey,
        int gameId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey) || gameId <= 0) return [];

        // Only use valid SteamGridDB v2 grid dimensions (note: 460x690 is NOT valid in SGDB API v2).
        string[] urls =
        [
            $"{SgdbBaseUrl}/grids/game/{gameId}?dimensions=600x900&types=static&nsfw=false&humor=false",
            $"{SgdbBaseUrl}/grids/game/{gameId}?dimensions=600x900&nsfw=false&humor=false",
            $"{SgdbBaseUrl}/grids/game/{gameId}?dimensions=660x930,342x482&types=static&nsfw=false&humor=false",
            $"{SgdbBaseUrl}/grids/game/{gameId}?nsfw=false&humor=false"
        ];

        List<SteamGridDbArtworkItem> items = [];
        foreach (string url in urls)
        {
            try
            {
                items = await FetchArtworkListAsync(apiKey, url, ct).ConfigureAwait(false);
                if (items.Count > 0) break;
            }
            catch (SteamGridDbAuthException)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }
        }

        return items
            .OrderByDescending(i => IsExactTwoByThree(i.Width, i.Height) ? 1 : 0)
            .ThenByDescending(i => i.Width >= 600 && i.Height >= 900 ? 1 : 0)
            .ThenByDescending(i => IsStaticRasterMime(i.Mime) ? 1 : 0)
            .ThenByDescending(i => i.Score)
            .ToList();
    }

    public static async Task<List<SteamGridDbArtworkItem>> GetHeroesForGameAsync(
        string apiKey,
        int gameId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey) || gameId <= 0) return [];

        string[] urls =
        [
            $"{SgdbBaseUrl}/heroes/game/{gameId}?types=static&nsfw=false&humor=false",
            $"{SgdbBaseUrl}/heroes/game/{gameId}"
        ];

        List<SteamGridDbArtworkItem> items = [];
        foreach (string url in urls)
        {
            try
            {
                items = await FetchArtworkListAsync(apiKey, url, ct).ConfigureAwait(false);
                if (items.Count > 0) break;
            }
            catch (SteamGridDbAuthException)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }
        }

        return items
            .OrderByDescending(i => IsStaticRasterMime(i.Mime) ? 1 : 0)
            .ThenByDescending(i => i.Score)
            .ToList();
    }

    public static async Task<(byte[] Bytes, string Ext)> DownloadImageBytesAsync(string url, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        using HttpResponseMessage resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (bytes.Length == 0)
        {
            throw new InvalidOperationException("Remote image returned empty body.");
        }

        string? mediaType = resp.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
        string ext = mediaType switch
        {
            "image/png" => ".png",
            "image/jpeg" or "image/jpg" => ".jpg",
            "image/webp" => ".webp",
            _ => InferExtFromUrl(url)
        };
        return (bytes, ext);
    }

    public static async Task<ScrapedWikiMetadata?> ScrapeWikipediaMetadataAsync(
        string cleanTitle,
        string platform,
        CancellationToken ct = default,
        string? fallbackTitle = null)
    {
        if (string.IsNullOrWhiteSpace(cleanTitle) && string.IsNullOrWhiteSpace(fallbackTitle)) return null;

        try
        {
            string? platHint = platform.Trim().ToLowerInvariant() switch
            {
                PlatformIds.N64 => "Nintendo 64",
                PlatformIds.Ps1 => "PlayStation",
                PlatformIds.Ps2 => "PlayStation 2",
                PlatformIds.Saturn => "Sega Saturn",
                PlatformIds.Psp => "PlayStation Portable",
                PlatformIds.PsVita => "PlayStation Vita",
                PlatformIds.WiiU => "Wii U",
                "xbox" => "Xbox",
                _ => null
            };

            var titleQueue = new List<string>();
            if (!string.IsNullOrWhiteSpace(cleanTitle)) titleQueue.Add(cleanTitle.Trim());
            if (!string.IsNullOrWhiteSpace(fallbackTitle)
                && !string.Equals(fallbackTitle.Trim(), cleanTitle.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                titleQueue.Add(fallbackTitle.Trim());
            }

            foreach (string titleTerm in titleQueue)
            {
                var queries = new List<string>();
                if (!string.IsNullOrWhiteSpace(platHint))
                {
                    queries.Add($"{titleTerm} {platHint} video game");
                }
                queries.Add($"{titleTerm} video game");

                var allHits = new List<(string Title, string Snippet)>();
                var seenTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (string q in queries)
                {
                    string searchUrl =
                        $"https://en.wikipedia.org/w/api.php?action=query&list=search&srsearch={Uri.EscapeDataString(q)}&srlimit=10&format=json";
                    using HttpResponseMessage searchResp = await Http.GetAsync(searchUrl, ct).ConfigureAwait(false);
                    if (!searchResp.IsSuccessStatusCode) continue;

                    await using Stream searchStream = await searchResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    using JsonDocument searchDoc = await JsonDocument.ParseAsync(searchStream, cancellationToken: ct).ConfigureAwait(false);
                    if (!searchDoc.RootElement.TryGetProperty("query", out JsonElement queryEl)
                        || !queryEl.TryGetProperty("search", out JsonElement resultsEl)
                        || resultsEl.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (JsonElement item in resultsEl.EnumerateArray())
                    {
                        string t = item.TryGetProperty("title", out JsonElement tEl) ? (tEl.GetString() ?? "") : "";
                        string s = item.TryGetProperty("snippet", out JsonElement sEl) ? (sEl.GetString() ?? "") : "";
                        if (!string.IsNullOrWhiteSpace(t) && seenTitles.Add(t))
                        {
                            allHits.Add((t, s));
                        }
                    }

                    List<string> earlyRanked = RankWikipediaPages(allHits, titleTerm, platform);
                    foreach (string pageCandidate in earlyRanked.Take(3))
                    {
                        ScrapedWikiMetadata? validated = await TryFetchValidatedWikipediaPageAsync(pageCandidate, platform, ct).ConfigureAwait(false);
                        if (validated is not null)
                        {
                            return validated;
                        }
                    }
                }

                List<string> remainingRanked = RankWikipediaPages(allHits, titleTerm, platform);
                foreach (string pageCandidate in remainingRanked.Skip(3).Take(3))
                {
                    ScrapedWikiMetadata? validated = await TryFetchValidatedWikipediaPageAsync(pageCandidate, platform, ct).ConfigureAwait(false);
                    if (validated is not null)
                    {
                        return validated;
                    }
                }
            }

            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<ScrapedWikiMetadata?> TryFetchValidatedWikipediaPageAsync(
        string pageTitle,
        string platform,
        CancellationToken ct)
    {
        string summaryUrl = $"https://en.wikipedia.org/api/rest_v1/page/summary/{Uri.EscapeDataString(pageTitle)}";
        using HttpResponseMessage sumResp = await Http.GetAsync(summaryUrl, ct).ConfigureAwait(false);
        if (!sumResp.IsSuccessStatusCode) return null;

        await using Stream sumStream = await sumResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using JsonDocument sumDoc = await JsonDocument.ParseAsync(sumStream, cancellationToken: ct).ConfigureAwait(false);
        JsonElement root = sumDoc.RootElement;

        string? pageType = root.TryGetProperty("type", out JsonElement typeEl) ? typeEl.GetString() : null;
        if (string.Equals(pageType, "disambiguation", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string? extract = root.TryGetProperty("extract", out JsonElement extEl) ? extEl.GetString() : null;
        if (!string.IsNullOrWhiteSpace(extract) && !ContainsGameContext(extract))
        {
            return null;
        }

        string? canonicalTitle = root.TryGetProperty("title", out JsonElement titleEl) ? titleEl.GetString() : pageTitle;
        if (!string.IsNullOrWhiteSpace(canonicalTitle))
        {
            canonicalTitle = Regex.Replace(canonicalTitle, @"\s*\((?:video game|[\d]{4} video game|(?:Nintendo 64|PlayStation(?: 2)?|Xbox) video game)\)$", "", RegexOptions.IgnoreCase).Trim();
        }

        string? wikiUrl = null;
        if (root.TryGetProperty("content_urls", out JsonElement cuEl)
            && cuEl.TryGetProperty("desktop", out JsonElement deskEl)
            && deskEl.TryGetProperty("page", out JsonElement pageEl))
        {
            wikiUrl = pageEl.GetString();
        }
        string? wikibaseId = root.TryGetProperty("wikibase_item", out JsonElement wbEl) ? wbEl.GetString() : null;

        string? developer = null;
        string? publisher = null;
        string? genre = null;
        string? releaseDate = null;
        string? releaseYear = null;
        List<string> platformQids = [];

        if (!string.IsNullOrWhiteSpace(wikibaseId))
        {
            (developer, publisher, genre, releaseDate, releaseYear, platformQids) =
                await FetchWikidataFactsAsync(wikibaseId, ct).ConfigureAwait(false);
        }

        if (!IsCompatiblePlatformAndYear(platform, extract, platformQids, releaseYear))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(developer) && !string.IsNullOrWhiteSpace(extract))
        {
            developer = ExtractDeveloperFromSummary(extract);
        }

        return new ScrapedWikiMetadata(
            canonicalTitle,
            string.IsNullOrWhiteSpace(extract) ? null : extract.Trim(),
            developer,
            publisher,
            genre,
            releaseDate,
            releaseYear,
            wikiUrl);
    }

    public static async Task<GameScrapeResult> ScrapeSingleGameAsync(
        UnifiedGameEntry game,
        GameMetadataService metaService,
        string? apiKey,
        string? customSearchQuery = null,
        bool overwriteCover = false,
        bool overwriteMetadata = false,
        bool manualScrape = false,
        CancellationToken ct = default)
    {
        GameMetadataRecord rec = metaService.GetOrCreate(game.GameKey);
        if (manualScrape)
        {
            rec.SuppressAutoScrape = false;
        }
        string cleanRawTitle = CleanTitleForSearch(game.RawTitle);
        string searchQuery = !string.IsNullOrWhiteSpace(customSearchQuery)
            ? customSearchQuery.Trim()
            : (!string.IsNullOrWhiteSpace(rec.DisplayTitle) ? CleanTitleForSearch(rec.DisplayTitle) : cleanRawTitle);

        bool coverDownloaded = false;
        bool heroDownloaded = false;
        bool metadataUpdated = false;
        string? firstErr = null;

        bool needCover = overwriteCover || (!game.HasCoverImage && !rec.CoverIsCustom);
        bool needHero = !game.HasHeroImage;
        bool needYear = (overwriteMetadata || manualScrape || !rec.MetadataIsCustom)
            && string.IsNullOrWhiteSpace(rec.ReleaseYear);
        bool needWikiMeta = (overwriteMetadata || manualScrape || !rec.MetadataIsCustom)
            && (overwriteMetadata
                || string.IsNullOrWhiteSpace(rec.Summary)
                || string.IsNullOrWhiteSpace(rec.Developer)
                || string.IsNullOrWhiteSpace(rec.Publisher)
                || string.IsNullOrWhiteSpace(rec.Genre)
                || string.IsNullOrWhiteSpace(rec.ReleaseDate));

        SteamGridDbGameCandidate? matchedGame = null;
        if (!string.IsNullOrWhiteSpace(apiKey) && (needCover || needHero || needYear || needWikiMeta || string.IsNullOrWhiteSpace(rec.DisplayTitle)))
        {
            int? sgdbId = rec.SteamGridDbGameId;
            try
            {
                if (sgdbId is null || !string.IsNullOrWhiteSpace(customSearchQuery))
                {
                    List<SteamGridDbGameCandidate> candidates = await SearchGamesAsync(apiKey, searchQuery, ct).ConfigureAwait(false);
                    matchedGame = PickBestSgdbCandidate(candidates, searchQuery);
                    if (matchedGame is not null)
                    {
                        sgdbId = matchedGame.Id;
                        rec.SteamGridDbGameId = sgdbId;
                    }
                }
                else
                {
                    matchedGame = await GetGameByIdAsync(apiKey, sgdbId.Value, ct).ConfigureAwait(false);
                }
            }
            catch (SteamGridDbAuthException)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                firstErr ??= ex.Message;
            }

            if (sgdbId is int resolvedId)
            {
                if (needYear && matchedGame?.ReleaseDateUnix is long rdUnix && rdUnix > 0)
                {
                    DateTimeOffset dto = DateTimeOffset.FromUnixTimeSeconds(rdUnix);
                    rec.ReleaseYear = dto.UtcDateTime.Year.ToString(CultureInfo.InvariantCulture);
                    if (string.IsNullOrWhiteSpace(rec.ReleaseDate))
                    {
                        rec.ReleaseDate = dto.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    }
                    metadataUpdated = true;
                }

                if (needCover)
                {
                    try
                    {
                        List<SteamGridDbArtworkItem> grids = await GetGridsForGameAsync(apiKey, resolvedId, ct).ConfigureAwait(false);
                        SteamGridDbArtworkItem? bestGrid = grids.FirstOrDefault(g => !string.IsNullOrWhiteSpace(g.Url));
                        if (bestGrid is not null)
                        {
                            (byte[] imgBytes, string ext) = await DownloadImageBytesAsync(bestGrid.Url, ct).ConfigureAwait(false);
                            rec = metaService.SaveScrapedCoverBytes(game.GameKey, imgBytes, ext, markAsCustom: false);
                            rec.SteamGridDbGameId = resolvedId;
                            coverDownloaded = true;
                        }
                    }
                    catch (SteamGridDbAuthException)
                    {
                        throw;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        firstErr ??= ex.Message;
                    }
                }

                if (needHero)
                {
                    try
                    {
                        List<SteamGridDbArtworkItem> heroes = await GetHeroesForGameAsync(apiKey, resolvedId, ct).ConfigureAwait(false);
                        SteamGridDbArtworkItem? bestHero = heroes.FirstOrDefault(h => !string.IsNullOrWhiteSpace(h.Url));
                        if (bestHero is not null)
                        {
                            (byte[] heroBytes, string ext) = await DownloadImageBytesAsync(bestHero.Url, ct).ConfigureAwait(false);
                            rec = metaService.SaveScrapedHeroBytes(game.GameKey, heroBytes, ext);
                            rec.SteamGridDbGameId = resolvedId;
                            heroDownloaded = true;
                        }
                    }
                    catch (SteamGridDbAuthException)
                    {
                        throw;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        firstErr ??= ex.Message;
                    }
                }
            }
        }

        if (needCover && !coverDownloaded)
        {
            try
            {
                var keylessCover = await Golem.Sync.BoxArtScraperService.TryFetchCoverAsync(
                    game.Platform,
                    game.DisplayTitle,
                    rawTitle: game.RawTitle,
                    libretroSystem: null,
                    libretroName: null,
                    wikipediaSlug: null,
                    steamGridDbGameId: rec.SteamGridDbGameId,
                    steamGridDbApiKey: null,
                    ct: ct).ConfigureAwait(false);
                if (keylessCover is not null)
                {
                    rec = metaService.SaveScrapedCoverBytes(game.GameKey, keylessCover.Value.Bytes, keylessCover.Value.Extension, markAsCustom: false);
                    coverDownloaded = true;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                firstErr ??= ex.Message;
            }
        }

        if (needWikiMeta)
        {
            bool sgdbIsExpandedTitle = matchedGame is not null
                && ShouldAdoptCanonicalTitle(searchQuery, matchedGame.Name)
                && !string.Equals(matchedGame.Name.Trim(), searchQuery.Trim(), StringComparison.OrdinalIgnoreCase);
            string primaryWikiQuery = sgdbIsExpandedTitle ? matchedGame!.Name.Trim() : searchQuery;
            string? fallbackWikiQuery = sgdbIsExpandedTitle ? searchQuery : null;

            ScrapedWikiMetadata? wiki = await ScrapeWikipediaMetadataAsync(
                primaryWikiQuery,
                game.Platform,
                ct,
                fallbackWikiQuery).ConfigureAwait(false);
            if (wiki is not null)
            {
                if (!rec.MetadataIsCustom && string.IsNullOrWhiteSpace(rec.DisplayTitle))
                {
                    string? fullCandidate = ShouldAdoptCanonicalTitle(cleanRawTitle, wiki.CanonicalTitle)
                        ? wiki.CanonicalTitle
                        : (matchedGame is not null && ShouldAdoptCanonicalTitle(cleanRawTitle, matchedGame.Name) ? matchedGame.Name : null);
                    if (!string.IsNullOrWhiteSpace(fullCandidate))
                    {
                        rec.DisplayTitle = fullCandidate.Trim();
                        metadataUpdated = true;
                    }
                }
                if ((overwriteMetadata || string.IsNullOrWhiteSpace(rec.Summary)) && !string.IsNullOrWhiteSpace(wiki.Summary))
                {
                    rec.Summary = wiki.Summary;
                    metadataUpdated = true;
                }
                if ((overwriteMetadata || string.IsNullOrWhiteSpace(rec.Developer)) && !string.IsNullOrWhiteSpace(wiki.Developer))
                {
                    rec.Developer = wiki.Developer;
                    metadataUpdated = true;
                }
                if ((overwriteMetadata || string.IsNullOrWhiteSpace(rec.Publisher)) && !string.IsNullOrWhiteSpace(wiki.Publisher))
                {
                    rec.Publisher = wiki.Publisher;
                    metadataUpdated = true;
                }
                if ((overwriteMetadata || string.IsNullOrWhiteSpace(rec.Genre)) && !string.IsNullOrWhiteSpace(wiki.Genre))
                {
                    rec.Genre = wiki.Genre;
                    metadataUpdated = true;
                }
                if ((overwriteMetadata || string.IsNullOrWhiteSpace(rec.ReleaseDate)) && !string.IsNullOrWhiteSpace(wiki.ReleaseDate))
                {
                    rec.ReleaseDate = wiki.ReleaseDate;
                    metadataUpdated = true;
                }
                if ((overwriteMetadata || string.IsNullOrWhiteSpace(rec.ReleaseYear)) && !string.IsNullOrWhiteSpace(wiki.ReleaseYear))
                {
                    rec.ReleaseYear = wiki.ReleaseYear;
                    metadataUpdated = true;
                }
                if ((overwriteMetadata || string.IsNullOrWhiteSpace(rec.WikipediaUrl)) && !string.IsNullOrWhiteSpace(wiki.WikipediaUrl))
                {
                    rec.WikipediaUrl = wiki.WikipediaUrl;
                    metadataUpdated = true;
                }
            }
        }
        else if (!rec.MetadataIsCustom && string.IsNullOrWhiteSpace(rec.DisplayTitle) && matchedGame is not null
            && ShouldAdoptCanonicalTitle(cleanRawTitle, matchedGame.Name))
        {
            rec.DisplayTitle = matchedGame.Name.Trim();
            metadataUpdated = true;
        }

        if (string.IsNullOrWhiteSpace(rec.PlatformLabel))
        {
            rec.PlatformLabel = GameLibraryService.FormatPlatformDisplayName(game.Platform);
        }
        rec.LastScrapedUtc = DateTime.UtcNow.ToString("O");
        metaService.SaveRecord(rec);

        return new GameScrapeResult(
            game.GameKey,
            firstErr is null,
            coverDownloaded,
            heroDownloaded,
            metadataUpdated,
            firstErr);
    }

    public static async Task<BulkScrapeSummary> ScrapeMissingAsync(
        IReadOnlyList<UnifiedGameEntry> games,
        GameMetadataService metaService,
        string? apiKey,
        IProgress<GameScrapeProgress>? progress = null,
        Action<string>? onGameUpdated = null,
        CancellationToken ct = default)
    {
        bool missingKey = string.IsNullOrWhiteSpace(apiKey);
        List<UnifiedGameEntry> targets = games
            .Where(g => g.NeedsCoverScrape || g.NeedsMetadataScrape)
            .ToList();

        int skippedCount = games.Count - targets.Count;
        int covers = 0;
        int heroes = 0;
        int metaUpdated = 0;
        int errors = 0;
        string? firstErr = null;
        bool cancelled = false;

        for (int i = 0; i < targets.Count; i++)
        {
            if (ct.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }

            UnifiedGameEntry game = targets[i];
            progress?.Report(new GameScrapeProgress(
                i + 1,
                targets.Count,
                game.DisplayTitle,
                $"Scraping {i + 1}/{targets.Count}: {game.DisplayTitle}…"));

            try
            {
                GameScrapeResult res = await ScrapeSingleGameAsync(game, metaService, apiKey, ct: ct).ConfigureAwait(false);
                if (res.CoverDownloaded) covers++;
                if (res.HeroDownloaded) heroes++;
                if (res.MetadataUpdated) metaUpdated++;
                if (!res.Success)
                {
                    errors++;
                    firstErr ??= res.ErrorMessage;
                }
                if (res.CoverDownloaded || res.HeroDownloaded || res.MetadataUpdated)
                {
                    onGameUpdated?.Invoke(game.GameKey);
                }
            }
            catch (SteamGridDbAuthException ex)
            {
                errors++;
                firstErr = ex.Message;
                break;
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                break;
            }
            catch (Exception ex)
            {
                errors++;
                firstErr ??= ex.Message;
            }

            if (i + 1 < targets.Count)
            {
                try
                {
                    await Task.Delay(150, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    break;
                }
            }
        }

        return new BulkScrapeSummary(
            games.Count,
            covers,
            heroes,
            metaUpdated,
            skippedCount,
            errors,
            firstErr,
            cancelled,
            missingKey);
    }

    internal static SteamGridDbGameCandidate? PickBestSgdbCandidate(
        IReadOnlyList<SteamGridDbGameCandidate> candidates,
        string cleanQuery)
    {
        if (candidates.Count == 0 || string.IsNullOrWhiteSpace(cleanQuery)) return null;

        List<string> queryTokens = TokenizeTitle(cleanQuery);
        if (queryTokens.Count == 0) return null;
        string joinedQuery = string.Join(" ", queryTokens);

        SteamGridDbGameCandidate? best = null;
        int bestScore = int.MinValue;

        foreach (SteamGridDbGameCandidate c in candidates)
        {
            List<string> candTokens = TokenizeTitle(c.Name);
            if (candTokens.Count == 0) continue;
            string joinedCand = string.Join(" ", candTokens);

            int baseScore = -1;
            if (string.Equals(c.Name.Trim(), cleanQuery.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                baseScore = 1000;
            }
            else if (string.Equals(joinedCand, joinedQuery, StringComparison.Ordinal))
            {
                baseScore = 900;
            }
            else if (c.Name.Trim().StartsWith(cleanQuery.Trim() + ":", StringComparison.OrdinalIgnoreCase))
            {
                baseScore = 700;
            }
            else if (queryTokens.Count >= 2 && queryTokens.All(qt => candTokens.Contains(qt, StringComparer.Ordinal)))
            {
                int extraTokens = candTokens.Count - queryTokens.Count;
                if (extraTokens <= 1)
                {
                    baseScore = 400 - (extraTokens * 100);
                }
            }

            if (baseScore < 0) continue;

            int score = baseScore + (c.Verified ? 20 : 0) - Math.Abs(c.Name.Length - cleanQuery.Length);
            if (score > bestScore)
            {
                bestScore = score;
                best = c;
            }
        }

        return best;
    }

    internal static string? PickBestWikipediaPage(
        IEnumerable<(string Title, string Snippet)> results,
        string cleanTitle,
        string platform)
        => RankWikipediaPages(results, cleanTitle, platform).FirstOrDefault();

    internal static List<string> RankWikipediaPages(
        IEnumerable<(string Title, string Snippet)> results,
        string cleanTitle,
        string platform)
    {
        if (string.IsNullOrWhiteSpace(cleanTitle)) return [];

        List<List<string>> queryVariants = BuildWikiQueryTokenVariants(cleanTitle);
        if (queryVariants.Count == 0) return [];

        string normPlat = (platform ?? "").Trim().ToLowerInvariant();
        var scored = new List<(string Title, int Score)>();

        foreach ((string title, string snippet) in results)
        {
            if (string.IsNullOrWhiteSpace(title)) continue;
            string lowerTitle = title.Trim().ToLowerInvariant();

            if (RejectedWikiTitlePrefixes.Any(p => lowerTitle.StartsWith(p, StringComparison.Ordinal))) continue;
            if (RejectedWikiTitleMarkers.Any(m => lowerTitle.Contains(m, StringComparison.Ordinal))) continue;
            if (IsWrongPlatformParenthetical(lowerTitle, normPlat)) continue;

            string coreTitle = TrailingParenDisambigRegex.Replace(title, "").Trim();
            List<string> coreTokens = TokenizeTitle(coreTitle);
            if (coreTokens.Count == 0) continue;

            int matchScore = ScoreWikiTitleMatch(queryVariants, coreTokens);
            if (matchScore < 0) continue;

            string combinedContext = title + " " + StripHtmlTags(snippet);
            if (!ContainsGameContext(combinedContext)) continue;

            int score = matchScore;
            if (HasPreferredPlatformHint(lowerTitle, snippet, normPlat)) score += 60;
            if (lowerTitle.Contains("video game", StringComparison.Ordinal)) score += 35;

            scored.Add((title, score));
        }

        return scored
            .OrderByDescending(x => x.Score)
            .Select(x => x.Title)
            .ToList();
    }

    private static List<List<string>> BuildWikiQueryTokenVariants(string cleanTitle)
    {
        var variants = new List<List<string>>();
        List<string> primary = TokenizeTitle(cleanTitle);
        if (primary.Count > 0) variants.Add(primary);

        if (cleanTitle.StartsWith("007 ", StringComparison.OrdinalIgnoreCase))
        {
            List<string> no007 = TokenizeTitle(cleanTitle[4..]);
            if (no007.Count > 0) variants.Add(no007);
        }
        return variants;
    }

    private static int ScoreWikiTitleMatch(List<List<string>> queryVariants, List<string> coreTokens)
    {
        string joinedCore = string.Join(" ", coreTokens);
        int best = -1;

        foreach (List<string> qTokens in queryVariants)
        {
            string joinedQ = string.Join(" ", qTokens);
            if (string.Equals(joinedCore, joinedQ, StringComparison.Ordinal))
            {
                best = Math.Max(best, 500);
                continue;
            }

            if (StartsWithTokens(coreTokens, qTokens, out int extra) && extra >= 1 && extra <= 5)
            {
                string firstExtra = coreTokens[qTokens.Count];
                bool queryEndedWithMarker = SequelMarkerTokens.Contains(qTokens[^1]);
                if (!SequelMarkerTokens.Contains(firstExtra) || queryEndedWithMarker)
                {
                    best = Math.Max(best, 420 - (extra * 15));
                }
                continue;
            }

            if (coreTokens.Count > 1
                && LeadingArticleTokens.Contains(coreTokens[0])
                && !LeadingArticleTokens.Contains(qTokens[0]))
            {
                List<string> strippedCore = coreTokens.Skip(1).ToList();
                if (strippedCore.Count == qTokens.Count && string.Equals(string.Join(" ", strippedCore), joinedQ, StringComparison.Ordinal))
                {
                    best = Math.Max(best, 470);
                }
                else if (StartsWithTokens(strippedCore, qTokens, out int strippedExtra) && strippedExtra is >= 1 and <= 5)
                {
                    string firstExtra = strippedCore[qTokens.Count];
                    bool queryEndedWithMarker = SequelMarkerTokens.Contains(qTokens[^1]);
                    if (!SequelMarkerTokens.Contains(firstExtra) || queryEndedWithMarker)
                    {
                        best = Math.Max(best, 390 - (strippedExtra * 15));
                    }
                }
            }
        }

        return best;
    }

    private static bool StartsWithTokens(List<string> full, List<string> prefix, out int extraCount)
    {
        extraCount = full.Count - prefix.Count;
        if (full.Count < prefix.Count) return false;
        for (int i = 0; i < prefix.Count; i++)
        {
            if (!string.Equals(full[i], prefix[i], StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    internal static bool ShouldAdoptCanonicalTitle(string? cleanRawTitle, string? canonicalTitle)
    {
        if (string.IsNullOrWhiteSpace(cleanRawTitle) || string.IsNullOrWhiteSpace(canonicalTitle))
        {
            return false;
        }

        string cleanTrim = cleanRawTitle.Trim();
        string candTrim = canonicalTitle.Trim();
        if (candTrim.Length > 96) return false;

        List<string> rawTokens = TokenizeTitle(cleanTrim);
        List<string> candTokens = TokenizeTitle(candTrim);
        if (rawTokens.Count == 0 || candTokens.Count < rawTokens.Count) return false;

        if (candTokens.Count == rawTokens.Count && StartsWithTokens(candTokens, rawTokens, out _))
        {
            return !string.Equals(cleanTrim, candTrim, StringComparison.Ordinal);
        }

        if (StartsWithTokens(candTokens, rawTokens, out int extra) && extra is >= 1 and <= 6)
        {
            string firstExtra = candTokens[rawTokens.Count];
            bool queryEndedWithMarker = SequelMarkerTokens.Contains(rawTokens[^1]);
            if (SequelMarkerTokens.Contains(firstExtra) && !queryEndedWithMarker)
            {
                return false;
            }

            if (candTrim.StartsWith(cleanTrim, StringComparison.OrdinalIgnoreCase))
            {
                char next = candTrim[cleanTrim.Length];
                return next is ':' or '-' or '—' or ' ';
            }

            return true;
        }

        return false;
    }

    internal static bool IsCompatiblePlatformAndYear(
        string platform,
        string? summaryExtract,
        IReadOnlyList<string> wikidataPlatformQids,
        string? releaseYear)
    {
        string normPlat = (platform ?? "").Trim().ToLowerInvariant();
        string lowerExtract = (summaryExtract ?? "").ToLowerInvariant();

        bool summaryConfirmsTarget = normPlat switch
        {
            PlatformIds.Ps2 => lowerExtract.Contains("playstation 2", StringComparison.Ordinal) || lowerExtract.Contains("ps2", StringComparison.Ordinal),
            PlatformIds.N64 => lowerExtract.Contains("nintendo 64", StringComparison.Ordinal) || lowerExtract.Contains("n64", StringComparison.Ordinal),
            PlatformIds.Ps1 => Ps1ExtractRegex.IsMatch(lowerExtract),
            PlatformIds.Saturn => lowerExtract.Contains("sega saturn", StringComparison.Ordinal) || lowerExtract.Contains("saturn", StringComparison.Ordinal),
            PlatformIds.Psp => lowerExtract.Contains("playstation portable", StringComparison.Ordinal) || lowerExtract.Contains("psp", StringComparison.Ordinal),
            PlatformIds.PsVita => lowerExtract.Contains("playstation vita", StringComparison.Ordinal) || lowerExtract.Contains("ps vita", StringComparison.Ordinal),
            PlatformIds.WiiU => lowerExtract.Contains("wii u", StringComparison.Ordinal) || lowerExtract.Contains("wiiu", StringComparison.Ordinal),
            PlatformIds.Pc => lowerExtract.Contains("microsoft windows", StringComparison.Ordinal)
                              || lowerExtract.Contains("windows", StringComparison.Ordinal)
                              || lowerExtract.Contains("ms-dos", StringComparison.Ordinal)
                              || lowerExtract.Contains("personal computer", StringComparison.Ordinal),
            _ => true
        };

        if (wikidataPlatformQids.Count > 0)
        {
            string[] expectedQids = normPlat switch
            {
                PlatformIds.Ps2 => ["Q10680"],
                PlatformIds.N64 => ["Q184839"],
                PlatformIds.Ps1 => ["Q10677"],
                PlatformIds.Saturn => ["Q200912"],
                PlatformIds.Psp => ["Q170325"],
                PlatformIds.PsVita => ["Q188808"],
                PlatformIds.WiiU => ["Q56942"],
                PlatformIds.Pc => ["Q1406", "Q16338", "Q170434", "Q388", "Q14116"],
                _ => []
            };
            if (expectedQids.Length > 0)
            {
                bool qidMatches = wikidataPlatformQids.Any(q => expectedQids.Contains(q, StringComparer.OrdinalIgnoreCase));
                if (!qidMatches && !summaryConfirmsTarget)
                {
                    return false;
                }
            }
        }

        if (!summaryConfirmsTarget
            && int.TryParse((releaseYear ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int yr))
        {
            bool plausibleYear = normPlat switch
            {
                PlatformIds.Ps2 => yr is >= 1999 and <= 2015,
                PlatformIds.N64 => yr is >= 1995 and <= 2004,
                PlatformIds.Ps1 => yr is >= 1994 and <= 2007,
                PlatformIds.Saturn => yr is >= 1994 and <= 2001,
                PlatformIds.Psp => yr is >= 2004 and <= 2016,
                PlatformIds.PsVita => yr is >= 2011 and <= 2022,
                PlatformIds.WiiU => yr is >= 2012 and <= 2020,
                _ => true
            };
            if (!plausibleYear)
            {
                return false;
            }
        }

        return true;
    }

    private static string? ExtractDeveloperFromSummary(string extract)
    {
        Match m = DeveloperExtractRegex.Match(extract);
        if (!m.Success) return null;
        string studio = m.Groups[1].Value.Trim(' ', ',', '.');
        return studio.Length >= 2 && studio.Length <= 45 ? studio : null;
    }

    private static bool IsWrongPlatformParenthetical(string lowerTitle, string normPlat)
    {
        int openIdx = lowerTitle.LastIndexOf('(');
        if (openIdx < 0) return false;
        string paren = lowerTitle[openIdx..];

        if (paren.Contains("gbc", StringComparison.Ordinal)
            || paren.Contains("game boy", StringComparison.Ordinal)
            || paren.Contains("gba", StringComparison.Ordinal)
            || paren.Contains("snes", StringComparison.Ordinal)
            || paren.Contains("dreamcast", StringComparison.Ordinal)
            || paren.Contains("genesis", StringComparison.Ordinal))
        {
            return true;
        }

        if (normPlat == PlatformIds.N64)
        {
            if (paren.Contains("playstation", StringComparison.Ordinal)
                || paren.Contains("ps1", StringComparison.Ordinal)
                || paren.Contains("ps2", StringComparison.Ordinal)
                || paren.Contains("xbox", StringComparison.Ordinal))
            {
                return true;
            }
        }
        else if (normPlat == PlatformIds.Ps1)
        {
            if (paren.Contains("nintendo 64", StringComparison.Ordinal)
                || paren.Contains("n64", StringComparison.Ordinal)
                || paren.Contains("playstation 2", StringComparison.Ordinal)
                || paren.Contains("ps2", StringComparison.Ordinal))
            {
                return true;
            }
        }
        else if (normPlat == PlatformIds.Ps2)
        {
            if (paren.Contains("nintendo 64", StringComparison.Ordinal)
                || paren.Contains("n64", StringComparison.Ordinal)
                || (paren.Contains("playstation video game", StringComparison.Ordinal) && !paren.Contains("playstation 2", StringComparison.Ordinal))
                || paren.Contains("ps1", StringComparison.Ordinal))
            {
                return true;
            }
        }
        else if (normPlat == PlatformIds.Pc)
        {
            if (paren.Contains("nintendo 64", StringComparison.Ordinal)
                || paren.Contains("playstation 2", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasPreferredPlatformHint(string lowerTitle, string snippet, string normPlat)
    {
        string combined = lowerTitle + " " + snippet.ToLowerInvariant();
        return normPlat switch
        {
            PlatformIds.N64 => combined.Contains("nintendo 64", StringComparison.Ordinal) || combined.Contains("n64", StringComparison.Ordinal),
            PlatformIds.Ps1 => combined.Contains("playstation", StringComparison.Ordinal),
            PlatformIds.Ps2 => combined.Contains("playstation 2", StringComparison.Ordinal) || combined.Contains("ps2", StringComparison.Ordinal),
            PlatformIds.Saturn => combined.Contains("sega saturn", StringComparison.Ordinal) || combined.Contains("saturn", StringComparison.Ordinal),
            PlatformIds.Psp => combined.Contains("playstation portable", StringComparison.Ordinal) || combined.Contains("psp", StringComparison.Ordinal),
            PlatformIds.PsVita => combined.Contains("playstation vita", StringComparison.Ordinal) || combined.Contains("ps vita", StringComparison.Ordinal),
            PlatformIds.WiiU => combined.Contains("wii u", StringComparison.Ordinal) || combined.Contains("wiiu", StringComparison.Ordinal),
            PlatformIds.Pc => combined.Contains("windows", StringComparison.Ordinal) || combined.Contains("pc", StringComparison.Ordinal),
            _ => false
        };
    }

    private static bool ContainsGameContext(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string lower = text.ToLowerInvariant();
        return GameContextKeywords.Any(k => lower.Contains(k, StringComparison.Ordinal));
    }

    private static string StripHtmlTags(string? input)
        => string.IsNullOrWhiteSpace(input) ? "" : Regex.Replace(input, "<[^>]+>", " ");

    private static List<string> TokenizeTitle(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        string cleaned = NonAlnumTokenRegex.Replace(text.Trim().ToLowerInvariant(), " ");
        return cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    private static async Task<JsonDocument> SendSgdbGetJsonAsync(string apiKey, string url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        using HttpResponseMessage resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new SteamGridDbAuthException("SteamGridDB rejected the API key (HTTP 401/403). Check your key in Settings.");
        }
        resp.EnsureSuccessStatusCode();
        await using Stream stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
    }

    private static async Task<List<SteamGridDbArtworkItem>> FetchArtworkListAsync(string apiKey, string url, CancellationToken ct)
    {
        using JsonDocument doc = await SendSgdbGetJsonAsync(apiKey, url, ct).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("data", out JsonElement dataEl) || dataEl.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var items = new List<SteamGridDbArtworkItem>();
        foreach (JsonElement item in dataEl.EnumerateArray())
        {
            int id = item.TryGetProperty("id", out JsonElement idEl) && idEl.TryGetInt32(out int idVal) ? idVal : 0;
            string artUrl = item.TryGetProperty("url", out JsonElement urlEl) ? (urlEl.GetString() ?? "") : "";
            string thumb = item.TryGetProperty("thumb", out JsonElement thumbEl) ? (thumbEl.GetString() ?? artUrl) : artUrl;
            int width = item.TryGetProperty("width", out JsonElement wEl) && wEl.TryGetInt32(out int wVal) ? wVal : 0;
            int height = item.TryGetProperty("height", out JsonElement hEl) && hEl.TryGetInt32(out int hVal) ? hVal : 0;
            string style = item.TryGetProperty("style", out JsonElement sEl) ? (sEl.GetString() ?? "") : "";
            int score = item.TryGetProperty("score", out JsonElement scEl) && scEl.TryGetInt32(out int scVal) ? scVal : 0;
            string mime = item.TryGetProperty("mime", out JsonElement mEl) ? (mEl.GetString() ?? "") : "";
            string author = "";
            if (item.TryGetProperty("author", out JsonElement authEl) && authEl.ValueKind == JsonValueKind.Object
                && authEl.TryGetProperty("name", out JsonElement anEl))
            {
                author = anEl.GetString() ?? "";
            }
            if (!string.IsNullOrWhiteSpace(artUrl))
            {
                items.Add(new SteamGridDbArtworkItem(id, artUrl, thumb, width, height, style, score, mime, author));
            }
        }
        return items;
    }

    private static async Task<(string? Developer, string? Publisher, string? Genre, string? ReleaseDate, string? ReleaseYear, List<string> PlatformQids)>
        FetchWikidataFactsAsync(string qid, CancellationToken ct)
    {
        try
        {
            string entityUrl = $"https://www.wikidata.org/wiki/Special:EntityData/{Uri.EscapeDataString(qid)}.json";
            using HttpResponseMessage resp = await Http.GetAsync(entityUrl, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (null, null, null, null, null, []);

            await using Stream stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using JsonDocument doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

            if (!doc.RootElement.TryGetProperty("entities", out JsonElement entitiesEl)
                || !entitiesEl.TryGetProperty(qid, out JsonElement qEl)
                || !qEl.TryGetProperty("claims", out JsonElement claimsEl))
            {
                return (null, null, null, null, null, []);
            }

            List<string> devIds = ExtractEntityIds(claimsEl, "P178", 3);
            List<string> pubIds = ExtractEntityIds(claimsEl, "P123", 3);
            List<string> genreIds = ExtractEntityIds(claimsEl, "P136", 4);
            List<string> platformQids = ExtractEntityIds(claimsEl, "P400", 12);
            (string? releaseDate, string? releaseYear) = ExtractEarliestReleaseDate(claimsEl, "P577");

            HashSet<string> allIds = [.. devIds, .. pubIds, .. genreIds];
            Dictionary<string, string> labels = allIds.Count > 0
                ? await ResolveWikidataLabelsAsync(allIds, ct).ConfigureAwait(false)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            string? developer = JoinResolved(devIds, labels);
            string? publisher = JoinResolved(pubIds, labels);
            string? genre = JoinResolved(genreIds, labels);
            return (developer, publisher, genre, releaseDate, releaseYear, platformQids);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return (null, null, null, null, null, []);
        }
    }

    private static List<string> ExtractEntityIds(JsonElement claimsEl, string propId, int maxCount)
    {
        var ids = new List<string>();
        if (!claimsEl.TryGetProperty(propId, out JsonElement propArr) || propArr.ValueKind != JsonValueKind.Array)
        {
            return ids;
        }

        foreach (JsonElement claim in propArr.EnumerateArray())
        {
            if (claim.TryGetProperty("mainsnak", out JsonElement snak)
                && snak.TryGetProperty("datavalue", out JsonElement dv)
                && dv.TryGetProperty("value", out JsonElement val)
                && val.TryGetProperty("id", out JsonElement idEl)
                && idEl.GetString() is string idStr
                && !ids.Contains(idStr, StringComparer.OrdinalIgnoreCase))
            {
                ids.Add(idStr);
                if (ids.Count >= maxCount) break;
            }
        }
        return ids;
    }

    private static (string? ReleaseDate, string? ReleaseYear) ExtractEarliestReleaseDate(JsonElement claimsEl, string propId)
    {
        if (!claimsEl.TryGetProperty(propId, out JsonElement propArr) || propArr.ValueKind != JsonValueKind.Array)
        {
            return (null, null);
        }

        string? bestIso = null;
        foreach (JsonElement claim in propArr.EnumerateArray())
        {
            if (claim.TryGetProperty("mainsnak", out JsonElement snak)
                && snak.TryGetProperty("datavalue", out JsonElement dv)
                && dv.TryGetProperty("value", out JsonElement val)
                && val.TryGetProperty("time", out JsonElement timeEl)
                && timeEl.GetString() is string rawTime)
            {
                Match m = Regex.Match(rawTime, @"^\+?(\d{4})-(\d{2})-(\d{2})");
                if (!m.Success) continue;
                string yyyy = m.Groups[1].Value;
                string mm = m.Groups[2].Value;
                string dd = m.Groups[3].Value;
                string formatted = (mm == "00" || dd == "00") ? yyyy : $"{yyyy}-{mm}-{dd}";
                if (bestIso is null || string.CompareOrdinal(formatted, bestIso) < 0)
                {
                    bestIso = formatted;
                }
            }
        }

        if (bestIso is null) return (null, null);
        string year = bestIso.Length >= 4 ? bestIso[..4] : bestIso;
        return (bestIso, year);
    }

    private static async Task<Dictionary<string, string>> ResolveWikidataLabelsAsync(
        IEnumerable<string> qids,
        CancellationToken ct)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string joined = string.Join("|", qids);
        if (string.IsNullOrWhiteSpace(joined)) return map;

        string url = $"https://www.wikidata.org/w/api.php?action=wbgetentities&ids={Uri.EscapeDataString(joined)}&props=labels&languages=en&format=json";
        using HttpResponseMessage resp = await Http.GetAsync(url, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return map;

        await using Stream stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using JsonDocument doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("entities", out JsonElement entitiesEl)) return map;

        foreach (JsonProperty prop in entitiesEl.EnumerateObject())
        {
            if (prop.Value.TryGetProperty("labels", out JsonElement labelsEl)
                && labelsEl.TryGetProperty("en", out JsonElement enEl)
                && enEl.TryGetProperty("value", out JsonElement valEl)
                && valEl.GetString() is string labelText
                && !string.IsNullOrWhiteSpace(labelText))
            {
                map[prop.Name] = labelText;
            }
        }
        return map;
    }

    private static string? JoinResolved(List<string> ids, Dictionary<string, string> labels)
    {
        List<string> resolved = ids
            .Where(id => labels.TryGetValue(id, out _))
            .Select(id => labels[id])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return resolved.Count > 0 ? string.Join(", ", resolved) : null;
    }

    private static bool IsExactTwoByThree(int width, int height)
        => width > 0 && height > 0 && Math.Abs((double)width / height - (2.0 / 3.0)) < 0.03;

    private static bool IsStaticRasterMime(string mime)
        => string.Equals(mime, "image/png", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mime, "image/jpeg", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mime, "image/webp", StringComparison.OrdinalIgnoreCase);

    private static string InferExtFromUrl(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            string ext = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
            if (ext is ".png" or ".jpg" or ".jpeg" or ".webp")
            {
                return ext == ".jpeg" ? ".jpg" : ext;
            }
        }
        return ".png";
    }

    public static void RunSelfTest()
    {
        string c1 = CleanTitleForSearch("Michigan - Report from Hell (Europe) (En,Fr,Es,It)");
        if (!string.Equals(c1, "Michigan: Report from Hell", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"CleanTitleForSearch failed on Michigan: '{c1}'");
        }
        string c2 = CleanTitleForSearch("Armorines - Project S.W.A.R.M. (U) [!]");
        if (!string.Equals(c2, "Armorines: Project S.W.A.R.M.", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"CleanTitleForSearch failed on Armorines: '{c2}'");
        }
        string c3 = CleanTitleForSearch("Castlevania - Legacy of Darkness (U) [!]");
        if (!string.Equals(c3, "Castlevania: Legacy of Darkness", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"CleanTitleForSearch failed on Castlevania: '{c3}'");
        }
        string c4 = CleanTitleForSearch("007 The World Is Not Enough");
        if (!string.Equals(c4, "007 The World Is Not Enough", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"CleanTitleForSearch failed on 007: '{c4}'");
        }

        // Verify strict SGDB matching
        var mercPick = PickBestSgdbCandidate(
            [new SteamGridDbGameCandidate(5252733, "Mercenaries: Playground of Destruction", null, true, [])],
            "Mercenaries");
        if (mercPick is null || mercPick.Id != 5252733)
        {
            throw new InvalidOperationException("PickBestSgdbCandidate should accept Mercenaries -> Mercenaries: Playground of Destruction.");
        }
        var chernobylBad = PickBestSgdbCandidate(
            [new SteamGridDbGameCandidate(5548748, "Chernobyl", null, true, [])],
            "Chernobyl Underground");
        if (chernobylBad is not null)
        {
            throw new InvalidOperationException("PickBestSgdbCandidate should reject 'Chernobyl' for 'Chernobyl Underground'.");
        }
        var midgardBad = PickBestSgdbCandidate(
            [new SteamGridDbGameCandidate(5565862, "Midgard Arena", null, true, [])],
            "Midgard");
        if (midgardBad is not null)
        {
            throw new InvalidOperationException("PickBestSgdbCandidate should reject 'Midgard Arena' for 'Midgard'.");
        }

        // Verify strict Wikipedia matching & blacklist
        string? badWiki = PickBestWikipediaPage(
            [
                ("Marina Ribatski", "Brazilian singer"),
                ("Dirty bomb", "radiological weapon"),
                ("Video games in Germany", "video games player base"),
                ("List of video games released in 2026", "video game releases"),
                ("Medal of Honor (video game series)", "first-person shooter video game series"),
                ("The World Is Not Enough (GBC video game)", "2001 action-adventure video game for the Game Boy Color")
            ],
            "007 The World Is Not Enough",
            PlatformIds.N64);
        if (badWiki is not null)
        {
            throw new InvalidOperationException($"PickBestWikipediaPage should have rejected '{badWiki}'.");
        }

        string? good007 = PickBestWikipediaPage(
            [
                ("The World Is Not Enough (GBC video game)", "Game Boy Color video game"),
                ("The World Is Not Enough (Nintendo 64 video game)", "2000 first-person shooter video game developed by Eurocom for Nintendo 64")
            ],
            "007 The World Is Not Enough",
            PlatformIds.N64);
        if (!string.Equals(good007, "The World Is Not Enough (Nintendo 64 video game)", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"PickBestWikipediaPage failed to pick N64 version for 007: '{good007}'.");
        }

        string? goodBh = PickBestWikipediaPage(
            [("Body Harvest", "1998 action-adventure video game developed by DMA Design for the Nintendo 64")],
            "Body Harvest",
            PlatformIds.N64);
        if (!string.Equals(goodBh, "Body Harvest", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"PickBestWikipediaPage failed on Body Harvest: '{goodBh}'.");
        }

        string? goodMerc = PickBestWikipediaPage(
            [
                ("MechWarrior 2: Mercenaries", "1996 mech simulation game developed by Activision for Microsoft Windows"),
                ("Mercenaries 2: World in Flames", "2008 action-adventure video game for PlayStation 2"),
                ("Mercenaries: Playground of Destruction", "2005 third-person shooter video game developed by Pandemic Studios for PlayStation 2")
            ],
            "Mercenaries",
            PlatformIds.Ps2);
        if (!string.Equals(goodMerc, "Mercenaries: Playground of Destruction", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"PickBestWikipediaPage failed on PS2 Mercenaries: '{goodMerc}'.");
        }

        string? badMidgard = PickBestWikipediaPage(
            [("Tribes of Midgard", "2021 survival action role-playing video game for PlayStation 5 and Windows")],
            "Midgard",
            PlatformIds.Pc);
        if (badMidgard is not null)
        {
            throw new InvalidOperationException($"PickBestWikipediaPage should have rejected '{badMidgard}' for 'Midgard'.");
        }

        if (IsCompatiblePlatformAndYear(PlatformIds.Ps2, "MechWarrior 2: Mercenaries is a 1996 game for MS-DOS.", ["Q1406", "Q170434"], "1996"))
        {
            throw new InvalidOperationException("IsCompatiblePlatformAndYear should reject 1996 PC/DOS game on PS2.");
        }
        if (!IsCompatiblePlatformAndYear(PlatformIds.Ps2, "Mercenaries: Playground of Destruction is a 2005 game for PlayStation 2.", ["Q10680"], "2005"))
        {
            throw new InvalidOperationException("IsCompatiblePlatformAndYear should accept 2005 PS2 game on PS2.");
        }
        if (!ShouldAdoptCanonicalTitle("Mercenaries", "Mercenaries: Playground of Destruction"))
        {
            throw new InvalidOperationException("ShouldAdoptCanonicalTitle should adopt subtitle expansion for Mercenaries.");
        }
        if (ShouldAdoptCanonicalTitle("007 The World Is Not Enough", "The World Is Not Enough"))
        {
            throw new InvalidOperationException("ShouldAdoptCanonicalTitle must not drop '007' prefix.");
        }

        string tempRoot = Path.Combine(Path.GetTempPath(), $"golem_meta_test_{Guid.NewGuid():N}");
        try
        {
            var metaSvc = new GameMetadataService(tempRoot);
            byte[] pngStub = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
            GameMetadataRecord rec = metaSvc.SaveScrapedCoverBytes("test-game", pngStub, ".png", markAsCustom: true);
            rec.Developer = "Test Studio";
            rec.Summary = "Custom description";
            metaSvc.SaveRecord(rec);

            var metaSvcReloaded = new GameMetadataService(tempRoot);
            GameMetadataRecord? loaded = metaSvcReloaded.Get("test-game");
            if (loaded is null || !loaded.CoverIsCustom || !string.Equals(loaded.Developer, "Test Studio", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("GameMetadataService persistence roundtrip failed.");
            }
            string? resolvedMedia = metaSvcReloaded.ResolveMediaPath(loaded.CoverFileName);
            if (string.IsNullOrWhiteSpace(resolvedMedia) || !File.Exists(resolvedMedia))
            {
                throw new InvalidOperationException("GameMetadataService ResolveMediaPath failed.");
            }

            GameMetadataRecord withHero = metaSvcReloaded.SaveScrapedHeroBytes("test-game", pngStub, ".png");
            withHero.SteamGridDbGameId = 12345;
            withHero.LastScrapedUtc = "2026-01-01T00:00:00Z";
            metaSvcReloaded.SaveRecord(withHero);

            GameMetadataRecord cleared = metaSvcReloaded.ClearGameInfo("test-game");
            if (cleared.CoverFileName is not null
                || cleared.HeroFileName is not null
                || cleared.SteamGridDbGameId is not null
                || cleared.LastScrapedUtc is not null
                || cleared.Developer is not null
                || cleared.Summary is not null
                || !cleared.SuppressAutoScrape
                || File.Exists(resolvedMedia))
            {
                throw new InvalidOperationException("GameMetadataService ClearGameInfo did not wipe all metadata and media.");
            }

            var clearedEntry = new UnifiedGameEntry { GameKey = "test-game", RawTitle = "Test Game", Metadata = cleared };
            if (clearedEntry.NeedsCoverScrape || clearedEntry.NeedsMetadataScrape)
            {
                throw new InvalidOperationException("Cleared entry should suppress auto cover & metadata scraping.");
            }
            var customMetaEntry = new UnifiedGameEntry
            {
                GameKey = "custom-meta",
                RawTitle = "Custom Meta",
                Metadata = new GameMetadataRecord { MetadataIsCustom = true }
            };
            if (customMetaEntry.NeedsMetadataScrape)
            {
                throw new InvalidOperationException("MetadataIsCustom entry should suppress auto metadata scraping.");
            }

            var proj = new ResolvedProjectRecord
            {
                Id = "n64_test_game",
                Title = "Test Game (USA)",
                Platform = PlatformIds.N64,
                Snapshot = new GameCanvasSnapshot { Title = "Test Game (USA)", PlatformId = PlatformIds.N64 }
            };
            var matchingMod = new ModProjectEntry
            {
                Id = "mod_test_game",
                Title = "Test Game",
                SourceProjectTitle = "Test Game (USA)",
                Platform = PlatformIds.N64
            };
            var standaloneMod = new ModProjectEntry
            {
                Id = "mod_standalone",
                Title = "Standalone Mod Game",
                Platform = PlatformIds.Ps1
            };

            List<UnifiedGameEntry> catalog = GameLibraryService.BuildUnifiedCatalog(
                [proj],
                [],
                [matchingMod, standaloneMod],
                metaSvcReloaded);
            if (catalog.Count != 2)
            {
                throw new InvalidOperationException($"Expected 2 deduplicated catalog entries, got {catalog.Count}.");
            }
            UnifiedGameEntry? deduped = catalog.FirstOrDefault(g => g.GameKey == GameLibraryService.BuildGameKey("Test Game (USA)"));
            if (deduped is null || deduped.Mods.Count != 1 || deduped.Snapshot is null)
            {
                throw new InvalidOperationException("GameLibraryService failed to deduplicate project + matching mod.");
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
            }
            catch { }
        }

        Console.WriteLine("[self-test] SteamGridDbService + GameMetadataService + GameLibraryService (OK)");
    }
}
