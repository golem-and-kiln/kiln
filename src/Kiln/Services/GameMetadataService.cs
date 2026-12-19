using System.Text.Json;
using Avalonia.Media.Imaging;
using DecompObserver.Models;

namespace DecompObserver.Services;

public sealed class GameMetadataService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly HashSet<string> SupportedImageExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp"
    };

    private readonly object _storeLock = new();
    private readonly object _bitmapLock = new();
    private readonly Dictionary<string, Bitmap> _bitmapCache = new(StringComparer.OrdinalIgnoreCase);
    private GameMetadataStore? _cachedStore;
    private DateTime _cachedStoreWriteUtc = DateTime.MinValue;

    public string GolemRoot { get; }
    public string MetadataFilePath { get; }
    public string MediaRoot { get; }
    public string ThumbnailsRoot => Path.Combine(MediaRoot, "thumbs");

    public GameMetadataService(WorkspaceRegistryService registry)
        : this(registry.GolemRoot)
    {
    }

    public GameMetadataService(string golemRoot)
    {
        GolemRoot = Path.GetFullPath(golemRoot);
        MetadataFilePath = Path.Combine(GolemRoot, "userdata", "game_metadata.json");
        MediaRoot = Path.Combine(GolemRoot, "userdata", "media");
    }

    public GameMetadataStore LoadStore(bool forceReload = false)
    {
        lock (_storeLock)
        {
            DateTime diskWriteUtc = File.Exists(MetadataFilePath)
                ? File.GetLastWriteTimeUtc(MetadataFilePath)
                : DateTime.MinValue;

            if (_cachedStore is not null && !forceReload && diskWriteUtc == _cachedStoreWriteUtc)
            {
                return _cachedStore;
            }

            GameMetadataStore loaded = new();
            if (File.Exists(MetadataFilePath))
            {
                try
                {
                    GameMetadataStore? parsed = JsonSerializer.Deserialize<GameMetadataStore>(
                        File.ReadAllText(MetadataFilePath));
                    if (parsed is not null)
                    {
                        loaded = parsed;
                    }
                }
                catch
                {
                }
            }

            var normalized = new Dictionary<string, GameMetadataRecord>(StringComparer.OrdinalIgnoreCase);
            if (loaded.Games is not null)
            {
                foreach ((string key, GameMetadataRecord? rec) in loaded.Games)
                {
                    if (string.IsNullOrWhiteSpace(key) || rec is null) continue;
                    rec.GameKey = string.IsNullOrWhiteSpace(rec.GameKey) ? key : rec.GameKey;
                    if (string.Equals(rec.CustomCardLabel?.Trim(), "In-Progress", StringComparison.OrdinalIgnoreCase))
                    {
                        rec.CustomCardLabel = "Playable";
                    }
                    normalized[key] = rec;
                }
            }

            loaded.Games = normalized;
            _cachedStore = loaded;
            _cachedStoreWriteUtc = diskWriteUtc;
            return _cachedStore;
        }
    }

    public GameMetadataRecord? Get(string gameKey)
    {
        if (string.IsNullOrWhiteSpace(gameKey)) return null;
        lock (_storeLock)
        {
            GameMetadataStore store = LoadStore();
            return store.Games.TryGetValue(gameKey, out GameMetadataRecord? rec) ? CloneRecord(rec) : null;
        }
    }

    public GameMetadataRecord GetOrCreate(string gameKey)
    {
        lock (_storeLock)
        {
            GameMetadataStore store = LoadStore();
            if (store.Games.TryGetValue(gameKey, out GameMetadataRecord? rec))
            {
                return CloneRecord(rec);
            }
            return new GameMetadataRecord { GameKey = gameKey };
        }
    }

    public void SaveRecord(GameMetadataRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.GameKey))
        {
            throw new ArgumentException("GameKey cannot be empty.", nameof(record));
        }

        lock (_storeLock)
        {
            GameMetadataStore store = LoadStore();
            store.Games[record.GameKey] = CloneRecord(record);
            PersistStoreLocked(store);
        }
    }

    public string? ResolveMediaPath(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        string trimmed = fileName.Trim();
        string candidate = Path.IsPathRooted(trimmed)
            ? trimmed
            : Path.Combine(MediaRoot, trimmed);
        if (File.Exists(candidate))
        {
            return candidate;
        }

        if (!Path.IsPathRooted(trimmed))
        {
            string stem = Path.GetFileNameWithoutExtension(trimmed);
            if (!string.IsNullOrWhiteSpace(stem)
                && (stem.EndsWith("_cover", StringComparison.OrdinalIgnoreCase)
                    || stem.EndsWith("_hero", StringComparison.OrdinalIgnoreCase)))
            {
                foreach (string ext in SupportedImageExts)
                {
                    string sibling = Path.Combine(MediaRoot, stem + ext);
                    if (File.Exists(sibling))
                    {
                        return sibling;
                    }
                }
            }
        }
        return null;
    }

    public GameMetadataRecord ImportCustomCover(string gameKey, string sourceFilePath)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
        {
            throw new FileNotFoundException("Selected cover image file was not found.", sourceFilePath);
        }

        string ext = Path.GetExtension(sourceFilePath).ToLowerInvariant();
        if (!SupportedImageExts.Contains(ext))
        {
            throw new InvalidOperationException("Unsupported image format. Please choose a PNG, JPG, JPEG, or WebP image.");
        }

        byte[] bytes = File.ReadAllBytes(sourceFilePath);
        if (bytes.Length == 0)
        {
            throw new InvalidOperationException("Selected cover image file is empty.");
        }

        return SaveCoverBytesInternal(gameKey, bytes, ext, markAsCustom: true);
    }

    public GameMetadataRecord SaveScrapedCoverBytes(string gameKey, byte[] bytes, string ext, bool markAsCustom = false)
    {
        if (bytes.Length == 0)
        {
            throw new InvalidOperationException("Downloaded cover image is empty.");
        }
        string normExt = NormalizeImageExt(ext);
        return SaveCoverBytesInternal(gameKey, bytes, normExt, markAsCustom);
    }

    public GameMetadataRecord SaveScrapedHeroBytes(string gameKey, byte[] bytes, string ext)
    {
        if (bytes.Length == 0)
        {
            throw new InvalidOperationException("Downloaded hero banner is empty.");
        }
        string normExt = NormalizeImageExt(ext);
        string safeKey = SanitizeFileSlug(gameKey);
        Directory.CreateDirectory(MediaRoot);
        DeleteExistingMediaVariants(safeKey, "hero");

        string fileName = $"{safeKey}_hero{normExt}";
        string destPath = Path.Combine(MediaRoot, fileName);
        WriteBytesAtomic(destPath, bytes);
        InvalidateBitmapCache(destPath);

        lock (_storeLock)
        {
            GameMetadataStore store = LoadStore();
            if (!store.Games.TryGetValue(gameKey, out GameMetadataRecord? rec))
            {
                rec = new GameMetadataRecord { GameKey = gameKey };
            }
            rec.HeroFileName = fileName;
            store.Games[gameKey] = rec;
            PersistStoreLocked(store);
            return CloneRecord(rec);
        }
    }

    public GameMetadataRecord RemoveCover(string gameKey)
    {
        string safeKey = SanitizeFileSlug(gameKey);
        DeleteExistingMediaVariants(safeKey, "cover");

        lock (_storeLock)
        {
            GameMetadataStore store = LoadStore();
            if (!store.Games.TryGetValue(gameKey, out GameMetadataRecord? rec))
            {
                rec = new GameMetadataRecord { GameKey = gameKey };
            }
            rec.CoverFileName = null;
            rec.CoverIsCustom = false;
            store.Games[gameKey] = rec;
            PersistStoreLocked(store);
            return CloneRecord(rec);
        }
    }

    public GameMetadataRecord ClearGameInfo(string gameKey)
    {
        string safeKey = SanitizeFileSlug(gameKey);
        DeleteExistingMediaVariants(safeKey, "cover");
        DeleteExistingMediaVariants(safeKey, "hero");

        lock (_storeLock)
        {
            GameMetadataStore store = LoadStore();
            var cleared = new GameMetadataRecord
            {
                GameKey = gameKey,
                SuppressAutoScrape = true
            };
            store.Games[gameKey] = cleared;
            PersistStoreLocked(store);
            return CloneRecord(cleared);
        }
    }

    public Bitmap? TryGetMemoryCachedBitmap(string? filePath, int decodeWidth = 340)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;

        try
        {
            string fullPath = Path.GetFullPath(filePath);
            long ticks = File.GetLastWriteTimeUtc(fullPath).Ticks;
            string cacheKey = $"{fullPath}|{ticks}|{decodeWidth}";

            lock (_bitmapLock)
            {
                return _bitmapCache.TryGetValue(cacheKey, out Bitmap? cached) ? cached : null;
            }
        }
        catch
        {
            return null;
        }
    }

    public Task<Bitmap?> LoadCachedBitmapAsync(string? filePath, int decodeWidth = 340, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(filePath))
        {
            return Task.FromResult<Bitmap?>(null);
        }

        Bitmap? memHit = TryGetMemoryCachedBitmap(filePath, decodeWidth);
        if (memHit is not null)
        {
            return Task.FromResult<Bitmap?>(memHit);
        }

        return Task.Run(() => ct.IsCancellationRequested ? null : LoadCachedBitmap(filePath, decodeWidth), ct);
    }

    public Bitmap? LoadCachedBitmap(string? filePath, int decodeWidth = 340)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;

        try
        {
            string fullPath = Path.GetFullPath(filePath);
            long ticks = File.GetLastWriteTimeUtc(fullPath).Ticks;
            string cacheKey = $"{fullPath}|{ticks}|{decodeWidth}";

            lock (_bitmapLock)
            {
                if (_bitmapCache.TryGetValue(cacheKey, out Bitmap? cached))
                {
                    return cached;
                }
            }

            Bitmap? bmp = null;
            string? thumbPath = decodeWidth > 0 ? GetThumbnailPath(fullPath, ticks, decodeWidth) : null;
            if (thumbPath is not null && File.Exists(thumbPath))
            {
                try
                {
                    byte[] thumbBytes = File.ReadAllBytes(thumbPath);
                    if (thumbBytes.Length > 0)
                    {
                        using var tms = new MemoryStream(thumbBytes, writable: false);
                        bmp = new Bitmap(tms);
                    }
                }
                catch
                {
                    bmp = null;
                }
            }

            if (bmp is null)
            {
                byte[] bytes = File.ReadAllBytes(fullPath);
                if (bytes.Length == 0) return null;

                using var ms = new MemoryStream(bytes, writable: false);
                bmp = decodeWidth > 0
                    ? Bitmap.DecodeToWidth(ms, decodeWidth)
                    : new Bitmap(ms);

                if (thumbPath is not null)
                {
                    TryWriteThumbnailFile(fullPath, decodeWidth, thumbPath, bmp);
                }
            }

            lock (_bitmapLock)
            {
                if (_bitmapCache.TryGetValue(cacheKey, out Bitmap? existing))
                {
                    bmp.Dispose();
                    return existing;
                }
                _bitmapCache[cacheKey] = bmp;
            }
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    public void InvalidateBitmapCache(string? fullPath = null)
    {
        lock (_bitmapLock)
        {
            if (string.IsNullOrWhiteSpace(fullPath))
            {
                _bitmapCache.Clear();
                return;
            }

            string normalized = Path.GetFullPath(fullPath);
            string prefix = normalized + "|";
            List<string> toRemove = _bitmapCache.Keys
                .Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (string key in toRemove)
            {
                _bitmapCache.Remove(key);
            }
            DeleteThumbnailsForSource(normalized);
        }
    }

    private string GetThumbnailPath(string fullSourcePath, long ticks, int decodeWidth)
    {
        string prefix = GetThumbnailFilePrefix(fullSourcePath);
        return Path.Combine(ThumbnailsRoot, $"{prefix}_w{decodeWidth}_{ticks}.png");
    }

    private static string GetThumbnailFilePrefix(string fullSourcePath)
    {
        string stem = SanitizeFileSlug(Path.GetFileNameWithoutExtension(fullSourcePath));
        byte[] hashBytes = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(fullSourcePath.ToLowerInvariant()));
        string hash8 = Convert.ToHexString(hashBytes, 0, 4).ToLowerInvariant();
        return $"{stem}_{hash8}";
    }

    private void TryWriteThumbnailFile(string fullSourcePath, int decodeWidth, string thumbPath, Bitmap bmp)
    {
        try
        {
            Directory.CreateDirectory(ThumbnailsRoot);
            string stalePattern = $"{GetThumbnailFilePrefix(fullSourcePath)}_w{decodeWidth}_*.*";
            foreach (string oldFile in Directory.EnumerateFiles(ThumbnailsRoot, stalePattern))
            {
                if (!string.Equals(oldFile, thumbPath, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(oldFile); } catch { }
                }
            }

            string tmp = Path.Combine(ThumbnailsRoot, $"{Path.GetFileNameWithoutExtension(thumbPath)}.{Guid.NewGuid():N}.tmp.png");
            try
            {
                bmp.Save(tmp);
                File.Move(tmp, thumbPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
        catch
        {
        }
    }

    private void DeleteThumbnailsForSource(string fullSourcePath)
    {
        try
        {
            if (!Directory.Exists(ThumbnailsRoot)) return;
            string pattern = $"{GetThumbnailFilePrefix(fullSourcePath)}_w*";
            foreach (string thumb in Directory.EnumerateFiles(ThumbnailsRoot, pattern))
            {
                try { File.Delete(thumb); } catch { }
            }
        }
        catch
        {
        }
    }

    private GameMetadataRecord SaveCoverBytesInternal(string gameKey, byte[] bytes, string ext, bool markAsCustom)
    {
        string safeKey = SanitizeFileSlug(gameKey);
        Directory.CreateDirectory(MediaRoot);
        DeleteExistingMediaVariants(safeKey, "cover");

        string fileName = $"{safeKey}_cover{ext}";
        string destPath = Path.Combine(MediaRoot, fileName);
        WriteBytesAtomic(destPath, bytes);
        InvalidateBitmapCache(destPath);

        lock (_storeLock)
        {
            GameMetadataStore store = LoadStore();
            if (!store.Games.TryGetValue(gameKey, out GameMetadataRecord? rec))
            {
                rec = new GameMetadataRecord { GameKey = gameKey };
            }
            rec.CoverFileName = fileName;
            rec.CoverIsCustom = markAsCustom;
            store.Games[gameKey] = rec;
            PersistStoreLocked(store);
            return CloneRecord(rec);
        }
    }

    private void DeleteExistingMediaVariants(string safeKey, string kind)
    {
        if (!Directory.Exists(MediaRoot)) return;
        foreach (string ext in SupportedImageExts)
        {
            string candidate = Path.Combine(MediaRoot, $"{safeKey}_{kind}{ext}");
            if (File.Exists(candidate))
            {
                try
                {
                    InvalidateBitmapCache(candidate);
                    File.Delete(candidate);
                }
                catch
                {
                }
            }
        }
    }

    private static void WriteBytesAtomic(string destPath, byte[] bytes)
    {
        string? dir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        string tmp = destPath + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, destPath, overwrite: true);
    }

    private void PersistStoreLocked(GameMetadataStore store)
    {
        string? dir = Path.GetDirectoryName(MetadataFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        string tmp = MetadataFilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(store, JsonOptions) + "\n");
        File.Move(tmp, MetadataFilePath, overwrite: true);
        _cachedStoreWriteUtc = File.Exists(MetadataFilePath)
            ? File.GetLastWriteTimeUtc(MetadataFilePath)
            : DateTime.MinValue;
    }

    private static string NormalizeImageExt(string? ext)
    {
        string norm = (ext ?? ".png").Trim().ToLowerInvariant();
        if (!norm.StartsWith('.')) norm = "." + norm;
        if (norm == ".jpeg") return ".jpg";
        return SupportedImageExts.Contains(norm) ? norm : ".png";
    }

    private static string SanitizeFileSlug(string gameKey)
        => PublishSanitizerService.GetGameSlug(gameKey);

    private static GameMetadataRecord CloneRecord(GameMetadataRecord src) => new()
    {
        GameKey = src.GameKey,
        DisplayTitle = src.DisplayTitle,
        SteamGridDbGameId = src.SteamGridDbGameId,
        CoverFileName = src.CoverFileName,
        HeroFileName = src.HeroFileName,
        CoverIsCustom = src.CoverIsCustom,
        MetadataIsCustom = src.MetadataIsCustom,
        SuppressAutoScrape = src.SuppressAutoScrape,
        ReleaseDate = src.ReleaseDate,
        ReleaseYear = src.ReleaseYear,
        Developer = src.Developer,
        Publisher = src.Publisher,
        Genre = src.Genre,
        PlatformLabel = src.PlatformLabel,
        Summary = src.Summary,
        Notes = src.Notes,
        WikipediaUrl = src.WikipediaUrl,
        CustomCardLabel = src.CustomCardLabel,
        PcSourceFormat = src.PcSourceFormat,
        LastScrapedUtc = src.LastScrapedUtc
    };
}
