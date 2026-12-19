using System.Globalization;
using System.Text;
using System.Text.Json;
using DecompObserver.Models;

namespace DecompObserver.Services;

public sealed record DecompPaceSample(
    string TimestampUtc,
    string GameKey,
    string Platform,
    long GameCodeBytes,
    long GameFunctions,
    long LiftedCodeBytes,
    long LiftedFunctions,
    long NamedFunctions,
    long ShadowFunctions);

public sealed record DecompPaceStats(
    double ActiveMinutes,
    double BytesPerHour,
    double FuncsPerHour,
    double LiveWeight,
    long SampledBytes,
    long SampledFuncs,
    string SourceLabel);

/// <summary>
/// Tracks append-only empirical decompilation velocity in userdata/decomp_pace_history.jsonl
/// and infers active session pace (filtering idle/overnight gaps) for Bayesian ETA blending.
/// </summary>
public static class DecompPaceTrackerService
{
    private const double IdleGapThresholdMinutes = 45.0;
    private const double MinActiveMinutes = 15.0;
    private const long MinSampledBytes = 32_768L;
    private const long MinSampledFuncs = 50L;

    private static readonly object SyncLock = new();
    private static readonly JsonSerializerOptions CompactJson = new() { WriteIndented = false };

    private sealed class RootHistoryState
    {
        public Dictionary<string, List<DecompPaceSample>> SamplesByGame { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, (long LiftedBytes, long LiftedFuncs, long NamedFuncs, long ShadowFuncs, DateTime LastUtc)> LastByGame { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly Dictionary<string, RootHistoryState> RootCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<(string DecompDir, int FileCount, long LatestTicks), DecompPaceStats?> CFileHistoryCache = new();

    public static string GetHistoryPath(string hubRoot)
        => Path.Combine(hubRoot, "userdata", "decomp_pace_history.jsonl");

    public static string BuildGameKey(GameCanvasSnapshot snap)
        => $"{(snap.PlatformId ?? "").Trim().ToLowerInvariant()}|{(snap.Title ?? "").Trim()}";

    public static void RecordSample(string? hubRoot, GameCanvasSnapshot? snap)
        => RecordSampleInternal(hubRoot, snap, DateTime.UtcNow);

    internal static void RecordSampleAt(string? hubRoot, GameCanvasSnapshot? snap, DateTime timestampUtc)
        => RecordSampleInternal(hubRoot, snap, timestampUtc);

    private static void RecordSampleInternal(string? hubRoot, GameCanvasSnapshot? snap, DateTime timestampUtc)
    {
        if (string.IsNullOrWhiteSpace(hubRoot)
            || snap?.Appraisal is not { IsExamined: true } a
            || a.GameCodeBytes <= 0)
        {
            return;
        }

        string normRoot;
        try
        {
            normRoot = Path.GetFullPath(hubRoot);
        }
        catch
        {
            return;
        }

        string gameKey = BuildGameKey(snap);
        if (string.IsNullOrWhiteSpace(snap.Title))
        {
            return;
        }

        DateTime utc = timestampUtc.Kind == DateTimeKind.Utc ? timestampUtc : timestampUtc.ToUniversalTime();

        lock (SyncLock)
        {
            RootHistoryState state = EnsureLoadedUnsafe(normRoot);
            if (state.LastByGame.TryGetValue(gameKey, out var prev)
                && prev.LiftedBytes == a.LiftedCodeBytes
                && prev.LiftedFuncs == a.LiftedFunctions
                && prev.NamedFuncs == a.NamedFunctions
                && prev.ShadowFuncs == a.ShadowVerifiedFunctions)
            {
                return;
            }

            var sample = new DecompPaceSample(
                utc.ToString("O"),
                gameKey,
                (snap.PlatformId ?? "").Trim().ToLowerInvariant(),
                a.GameCodeBytes,
                a.GameFunctions,
                a.LiftedCodeBytes,
                a.LiftedFunctions,
                a.NamedFunctions,
                a.ShadowVerifiedFunctions);

            if (!state.SamplesByGame.TryGetValue(gameKey, out List<DecompPaceSample>? list))
            {
                list = [];
                state.SamplesByGame[gameKey] = list;
            }
            list.Add(sample);
            state.LastByGame[gameKey] = (a.LiftedCodeBytes, a.LiftedFunctions, a.NamedFunctions, a.ShadowVerifiedFunctions, utc);

            try
            {
                string path = GetHistoryPath(normRoot);
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                string line = JsonSerializer.Serialize(sample, CompactJson) + "\n";
                File.AppendAllText(path, line, Encoding.UTF8);
            }
            catch
            {
                // Telemetry persistence is best-effort and must never break UI/scanning.
            }
        }
    }

    public static DecompPaceStats? ComputeLivePace(string? hubRoot, GameCanvasSnapshot? snap)
    {
        if (snap?.Appraisal is not { IsExamined: true } a || a.GameCodeBytes <= 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(hubRoot))
        {
            try
            {
                string normRoot = Path.GetFullPath(hubRoot);
                string gameKey = BuildGameKey(snap);
                List<DecompPaceSample>? samplesCopy = null;

                lock (SyncLock)
                {
                    RootHistoryState state = EnsureLoadedUnsafe(normRoot);
                    if (state.SamplesByGame.TryGetValue(gameKey, out List<DecompPaceSample>? list) && list.Count >= 2)
                    {
                        samplesCopy = list.ToList();
                    }
                }

                if (samplesCopy is not null)
                {
                    DecompPaceStats? fromSamples = ComputeFromSamples(samplesCopy);
                    if (fromSamples is not null)
                    {
                        return fromSamples;
                    }
                }
            }
            catch
            {
            }
        }

        return TryEstimateFromAuthoredCFiles(snap.DecompDir, a);
    }

    private static DecompPaceStats? ComputeFromSamples(List<DecompPaceSample> samples)
    {
        var parsed = new List<(DateTime Utc, DecompPaceSample Sample)>(samples.Count);
        foreach (DecompPaceSample s in samples)
        {
            if (DateTime.TryParse(s.TimestampUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime dt))
            {
                parsed.Add((dt.ToUniversalTime(), s));
            }
        }
        if (parsed.Count < 2)
        {
            return null;
        }
        parsed.Sort((x, y) => x.Utc.CompareTo(y.Utc));

        double activeMinutes = 0.0;
        long sampledBytes = 0L;
        long sampledFuncs = 0L;

        for (int i = 1; i < parsed.Count; i++)
        {
            (DateTime prevDt, DecompPaceSample prev) = parsed[i - 1];
            (DateTime currDt, DecompPaceSample curr) = parsed[i];
            double deltaMin = (currDt - prevDt).TotalMinutes;
            if (deltaMin <= 0.0 || deltaMin > IdleGapThresholdMinutes)
            {
                continue;
            }

            long dBytes = Math.Max(0L, curr.LiftedCodeBytes - prev.LiftedCodeBytes);
            long dFuncs = Math.Max(0L, curr.LiftedFunctions - prev.LiftedFunctions);
            activeMinutes += deltaMin;
            sampledBytes += dBytes;
            sampledFuncs += dFuncs;
        }

        if (activeMinutes < MinActiveMinutes || (sampledBytes < MinSampledBytes && sampledFuncs < MinSampledFuncs))
        {
            return null;
        }

        double hours = activeMinutes / 60.0;
        double bytesPerHour = sampledBytes > 0 ? sampledBytes / hours : 0.0;
        double funcsPerHour = sampledFuncs > 0 ? sampledFuncs / hours : 0.0;
        double weight = Math.Clamp(activeMinutes / (activeMinutes + 90.0), 0.0, 0.75);
        return new DecompPaceStats(
            ActiveMinutes: activeMinutes,
            BytesPerHour: bytesPerHour,
            FuncsPerHour: funcsPerHour,
            LiveWeight: weight,
            SampledBytes: sampledBytes,
            SampledFuncs: sampledFuncs,
            SourceLabel: $"Live telemetry ({hours:0.1}h active)");
    }

    private static DecompPaceStats? TryEstimateFromAuthoredCFiles(string? decompDir, DecompAppraisalMetrics a)
    {
        if (string.IsNullOrWhiteSpace(decompDir)
            || a.LiftedCodeBytes <= MinSampledBytes
            || a.LiftedFunctions < 20)
        {
            return null;
        }

        string gameSrcDir = Path.Combine(decompDir, "src", "game");
        if (!Directory.Exists(gameSrcDir))
        {
            return null;
        }

        try
        {
            var timestamps = new List<DateTime>();
            long latestTicks = 0L;
            foreach (string file in Directory.EnumerateFiles(gameSrcDir, "*.c", SearchOption.AllDirectories))
            {
                DateTime wt = File.GetLastWriteTimeUtc(file);
                timestamps.Add(wt);
                if (wt.Ticks > latestTicks)
                {
                    latestTicks = wt.Ticks;
                }
            }

            if (timestamps.Count < 5)
            {
                return null;
            }

            var cacheKey = (Path.GetFullPath(decompDir), timestamps.Count, latestTicks);
            lock (SyncLock)
            {
                if (CFileHistoryCache.TryGetValue(cacheKey, out DecompPaceStats? cached))
                {
                    return cached;
                }
            }

            timestamps.Sort();
            double activeMinutes = 0.0;
            DateTime sessionStart = timestamps[0];
            DateTime sessionEnd = timestamps[0];
            int sessionFiles = 1;

            for (int i = 1; i < timestamps.Count; i++)
            {
                DateTime t = timestamps[i];
                double gapMin = (t - sessionEnd).TotalMinutes;
                if (gapMin > IdleGapThresholdMinutes)
                {
                    activeMinutes += Math.Min(10.0, sessionFiles * 2.0) + Math.Max(0.0, (sessionEnd - sessionStart).TotalMinutes);
                    sessionStart = t;
                    sessionEnd = t;
                    sessionFiles = 1;
                }
                else
                {
                    sessionEnd = t;
                    sessionFiles++;
                }
            }
            activeMinutes += Math.Min(10.0, sessionFiles * 2.0) + Math.Max(0.0, (sessionEnd - sessionStart).TotalMinutes);

            DecompPaceStats? result = null;
            if (activeMinutes is >= 20.0 and <= 24.0 * 60.0)
            {
                double hours = activeMinutes / 60.0;
                double bytesPerHour = a.LiftedCodeBytes / hours;
                double funcsPerHour = a.LiftedFunctions / hours;
                if (bytesPerHour is >= 20_000.0 and <= 4_000_000.0)
                {
                    double weight = Math.Clamp(activeMinutes / (activeMinutes + 90.0), 0.0, 0.75);
                    result = new DecompPaceStats(
                        ActiveMinutes: activeMinutes,
                        BytesPerHour: bytesPerHour,
                        FuncsPerHour: funcsPerHour,
                        LiveWeight: weight,
                        SampledBytes: a.LiftedCodeBytes,
                        SampledFuncs: a.LiftedFunctions,
                        SourceLabel: $"Session pace (~{hours:0.1}h from .c history)");
                }
            }

            lock (SyncLock)
            {
                CFileHistoryCache[cacheKey] = result;
            }
            return result;
        }
        catch
        {
            return null;
        }
    }

    private static RootHistoryState EnsureLoadedUnsafe(string normRoot)
    {
        if (RootCache.TryGetValue(normRoot, out RootHistoryState? existing))
        {
            return existing;
        }

        var state = new RootHistoryState();
        string path = GetHistoryPath(normRoot);
        if (File.Exists(path))
        {
            try
            {
                foreach (string line in File.ReadLines(path))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        DecompPaceSample? s = JsonSerializer.Deserialize<DecompPaceSample>(line);
                        if (s is null || string.IsNullOrWhiteSpace(s.GameKey)) continue;
                        if (!state.SamplesByGame.TryGetValue(s.GameKey, out List<DecompPaceSample>? list))
                        {
                            list = [];
                            state.SamplesByGame[s.GameKey] = list;
                        }
                        list.Add(s);
                        DateTime utc = DateTime.TryParse(s.TimestampUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime dt)
                            ? dt.ToUniversalTime()
                            : DateTime.MinValue;
                        state.LastByGame[s.GameKey] = (s.LiftedCodeBytes, s.LiftedFunctions, s.NamedFunctions, s.ShadowFunctions, utc);
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
        }

        RootCache[normRoot] = state;
        return state;
    }

    public static void RunSelfTest()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"golem_pace_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            GameCanvasSnapshot MakeSnap(long liftedBytes, long liftedFuncs) => new()
            {
                PlatformId = PlatformIds.Ps2,
                Title = "PaceTestGame",
                Appraisal = new DecompAppraisalMetrics
                {
                    IsExamined = true,
                    GameCodeBytes = 4_000_000,
                    GameFunctions = 12_000,
                    LiftedCodeBytes = liftedBytes,
                    LiftedFunctions = liftedFuncs,
                    NamedFunctions = liftedFuncs
                }
            };

            DateTime t0 = new(2026, 12, 18, 1, 0, 0, DateTimeKind.Utc);
            // Wave 1: 20 minutes active (+100 KB, +400 fns)
            RecordSampleAt(tempRoot, MakeSnap(100_000, 400), t0);
            RecordSampleAt(tempRoot, MakeSnap(100_000, 400), t0.AddMinutes(5)); // duplicate must not emit extra line
            RecordSampleAt(tempRoot, MakeSnap(200_000, 800), t0.AddMinutes(20));

            // 4-hour overnight gap (must be filtered out)
            DateTime t1 = t0.AddMinutes(20).AddHours(4);
            RecordSampleAt(tempRoot, MakeSnap(200_000, 800), t1); // unchanged -> skipped
            RecordSampleAt(tempRoot, MakeSnap(250_000, 950), t1); // new wave baseline
            RecordSampleAt(tempRoot, MakeSnap(350_000, 1_350), t1.AddMinutes(20));

            string historyPath = GetHistoryPath(tempRoot);
            int lineCount = File.ReadAllLines(historyPath).Length;
            if (lineCount != 4)
            {
                throw new InvalidOperationException($"DecompPaceTrackerService expected 4 deduplicated JSONL samples, got {lineCount}.");
            }

            DecompPaceStats? stats = ComputeLivePace(tempRoot, MakeSnap(350_000, 1_350));
            if (stats is null)
            {
                throw new InvalidOperationException("DecompPaceTrackerService failed to compute live pace.");
            }
            if (stats.ActiveMinutes < 39.0 || stats.ActiveMinutes > 41.0)
            {
                throw new InvalidOperationException($"Idle gap filtering failed: expected ~40m active, got {stats.ActiveMinutes:0.1}m.");
            }
            if (stats.BytesPerHour < 250_000 || stats.BytesPerHour > 350_000)
            {
                throw new InvalidOperationException($"Unexpected BytesPerHour: {stats.BytesPerHour:0}");
            }
            if (stats.FuncsPerHour < 1_000 || stats.FuncsPerHour > 1_400)
            {
                throw new InvalidOperationException($"Unexpected FuncsPerHour: {stats.FuncsPerHour:0}");
            }
            if (stats.LiveWeight <= 0.0 || stats.LiveWeight > 0.75)
            {
                throw new InvalidOperationException($"LiveWeight out of [0, 0.75] bounds: {stats.LiveWeight:0.000}");
            }

            Console.WriteLine("[self-test] DecompPaceTrackerService JSONL + idle-gap filtering (OK)");
        }
        finally
        {
            lock (SyncLock)
            {
                RootCache.Remove(Path.GetFullPath(tempRoot));
            }
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
