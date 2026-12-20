using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Golem.Sync;

public sealed class SaveRevisionState
{
    public string GameId { get; set; } = "";
    public int Revision { get; set; }
    public int LastSyncedRevision { get; set; }
    public string CompositeSha256 { get; set; } = "";
    public string LastSyncedCompositeSha256 { get; set; } = "";
    public string LastOrigin { get; set; } = "";
    public string UpdatedUtc { get; set; } = "";
}

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter))]
public enum SaveSyncDirection
{
    UpToDate,
    PullFromRemote,
    PushToRemote,
    Conflict
}

public static class SaveRevisionTracker
{
    private static readonly object _saveLock = new();

    public static bool IsMetadataOnlyFile(string relativePath)
    {
        string fileName = Path.GetFileName((relativePath ?? "").Replace('\\', '/'));
        return string.Equals(fileName, "mods.json", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "mods.json.bak", StringComparison.OrdinalIgnoreCase);
    }

    public static string ComputeCompositeSha256(string memcardDir)
    {
        if (string.IsNullOrWhiteSpace(memcardDir) || !Directory.Exists(memcardDir))
        {
            return "";
        }

        List<string> files = Directory.EnumerateFiles(memcardDir, "*", SearchOption.AllDirectories)
            .Select(p => (FullPath: p, Rel: SyncPathHelper.NormalizeForwardSlashes(Path.GetRelativePath(memcardDir, p))))
            .Where(x => !IsMetadataOnlyFile(x.Rel))
            .OrderBy(x => x.Rel, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.FullPath)
            .ToList();

        if (files.Count == 0)
        {
            return "";
        }

        var sb = new StringBuilder();
        foreach (string file in files)
        {
            string rel = SyncPathHelper.NormalizeForwardSlashes(Path.GetRelativePath(memcardDir, file));
            string sha = SyncPathHelper.ComputeSha256(file);
            sb.Append(rel.ToLowerInvariant()).Append('|').Append(sha).Append('\n');
        }

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    public static SaveRevisionState LoadState(string statePath, string gameId)
    {
        if (!string.IsNullOrWhiteSpace(statePath) && File.Exists(statePath))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<SaveRevisionState>(
                    File.ReadAllText(statePath),
                    GolemSyncDefaults.JsonOptions);
                if (loaded is not null)
                {
                    loaded.GameId = string.IsNullOrWhiteSpace(loaded.GameId) ? gameId : loaded.GameId;
                    return loaded;
                }
            }
            catch
            {
            }
        }

        return new SaveRevisionState { GameId = gameId };
    }

    public static void SaveState(string statePath, SaveRevisionState state)
    {
        if (string.IsNullOrWhiteSpace(statePath)) return;
        string json = JsonSerializer.Serialize(state, GolemSyncDefaults.JsonOptions);
        lock (_saveLock)
        {
            string? tmp = null;
            try
            {
                string? parent = Path.GetDirectoryName(statePath);
                if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);
                tmp = $"{statePath}.{Guid.NewGuid():N}.tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, statePath, overwrite: true);
            }
            catch
            {
                if (tmp is not null)
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                }
            }
        }
    }

    public static SaveRevisionState RefreshAndGetState(
        string memcardDir,
        string statePath,
        string gameId,
        string localOrigin)
    {
        SaveRevisionState state = LoadState(statePath, gameId);
        string liveHash = ComputeCompositeSha256(memcardDir);

        if (string.IsNullOrEmpty(liveHash))
        {
            if (state.Revision == 0)
            {
                return state;
            }
            if (!string.IsNullOrEmpty(state.CompositeSha256))
            {
                state.CompositeSha256 = "";
                state.UpdatedUtc = DateTime.UtcNow.ToString("O");
                SaveState(statePath, state);
            }
            return state;
        }

        if (!string.Equals(liveHash, state.CompositeSha256, StringComparison.OrdinalIgnoreCase))
        {
            state.Revision = Math.Max(1, state.Revision + 1);
            state.CompositeSha256 = liveHash;
            state.LastOrigin = localOrigin;
            state.UpdatedUtc = DateTime.UtcNow.ToString("O");
            SaveState(statePath, state);
        }

        return state;
    }

    public static SaveRevisionState RecordSyncedState(
        string memcardDir,
        string statePath,
        string gameId,
        int syncedRevision,
        string origin)
    {
        SaveRevisionState state = LoadState(statePath, gameId);
        string liveHash = ComputeCompositeSha256(memcardDir);
        int effectiveRev = Math.Max(state.Revision, Math.Max(1, syncedRevision));
        state.Revision = effectiveRev;
        state.LastSyncedRevision = effectiveRev;
        state.CompositeSha256 = liveHash;
        state.LastSyncedCompositeSha256 = liveHash;
        state.LastOrigin = origin;
        state.UpdatedUtc = DateTime.UtcNow.ToString("O");
        SaveState(statePath, state);
        return state;
    }

    public static SaveSyncDirection EvaluateDirection(
        SaveRevisionState local,
        int remoteRevision,
        string? remoteCompositeSha)
    {
        string localSha = local.CompositeSha256 ?? "";
        string remoteSha = remoteCompositeSha ?? "";

        if (string.IsNullOrEmpty(localSha) && string.IsNullOrEmpty(remoteSha))
        {
            return SaveSyncDirection.UpToDate;
        }

        if (!string.IsNullOrEmpty(localSha)
            && !string.IsNullOrEmpty(remoteSha)
            && string.Equals(localSha, remoteSha, StringComparison.OrdinalIgnoreCase))
        {
            return SaveSyncDirection.UpToDate;
        }

        if (string.IsNullOrEmpty(localSha) && !string.IsNullOrEmpty(remoteSha))
        {
            return SaveSyncDirection.PullFromRemote;
        }

        if (!string.IsNullOrEmpty(localSha) && string.IsNullOrEmpty(remoteSha))
        {
            return SaveSyncDirection.PushToRemote;
        }

        bool localUnmodifiedSinceSync = local.Revision <= local.LastSyncedRevision
            && (string.IsNullOrEmpty(local.LastSyncedCompositeSha256)
                || string.Equals(localSha, local.LastSyncedCompositeSha256, StringComparison.OrdinalIgnoreCase));
        if (remoteRevision > local.Revision && localUnmodifiedSinceSync)
        {
            return SaveSyncDirection.PullFromRemote;
        }

        if (local.Revision > remoteRevision && remoteRevision <= local.LastSyncedRevision)
        {
            return SaveSyncDirection.PushToRemote;
        }

        return SaveSyncDirection.Conflict;
    }
}
