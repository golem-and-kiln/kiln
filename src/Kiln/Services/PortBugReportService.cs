using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DecompObserver.Models;

namespace DecompObserver.Services;

public sealed class PortBugReportItem
{
    public string Id { get; set; } = "";
    public string GameTitle { get; set; } = "";
    public string Platform { get; set; } = "";
    public string PcPortDir { get; set; } = "";
    public string? SemanticDir { get; set; }
    public string Status { get; set; } = "open";
    public string Timestamp { get; set; } = "";
    public string VBlank { get; set; } = "";
    public string PlayerNote { get; set; } = "";
    public string NotePreview { get; set; } = "";
    public string Origin { get; set; } = "player";
    public bool IsAutonomous { get; set; }
    public bool RequiresUserInspection { get; set; }
    public string InspectionReason { get; set; } = "";
    public string SystemSummary { get; set; } = "";
    public string SystemRaw { get; set; } = "";
    public List<(string Label, string Value)> SystemEntries { get; set; } = [];
    public List<(string Label, string Value)> CaptureEntries { get; set; } = [];
    public string? ZipPath { get; set; }
    public long ZipSizeBytes { get; set; }
    public long UnpackedSizeBytes { get; set; }
    public string UnpackedDir { get; set; } = "";
    public string? ScreenshotPath { get; set; }
    public string? AudioPath { get; set; }
    public List<string> Files { get; set; } = [];
    public DateTime SortUtc { get; set; }
}

public static class PortBugReportService
{
    public const long IdealBundleBytes = 2L * 1024L * 1024L;
    public const long MaxBundleBytes = 10L * 1024L * 1024L;
    private const string StampFileName = ".unpacked.stamp";
    private const string IndexFileName = "reports_index.json";
    private const string ArchivedDirName = "archived";

    public static string FormatBytes(long bytes)
    {
        if (bytes >= 1048576L)
        {
            return $"{bytes / 1048576.0:F2} MB";
        }
        if (bytes > 0)
        {
            long kb = Math.Max(1L, (bytes + 512L) / 1024L);
            return $"{kb} KB";
        }
        return "0 B";
    }

    public static bool IsAutonomousOrigin(string? origin) => (origin ?? "").Trim().ToLowerInvariant() switch
    {
        "autonomous" or "llm" or "agent" or "smoke" or "automated" or "system" => true,
        _ => false
    };

    public static bool IsLegacyAutomatedSmokeNote(string? playerNote)
    {
        string trimmed = (playerNote ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return false;
        }

        if (trimmed.StartsWith("Autonomous smoke", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("Automated smoke", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("smoke verification bundle", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("smoke test diagnostic capture", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("smoke bug-report bundle test", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("smoke bug report test", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return trimmed.StartsWith("Automated ", StringComparison.OrdinalIgnoreCase)
            && trimmed.Contains("smoke", StringComparison.OrdinalIgnoreCase);
    }

    public static bool ShouldAutoPurge(PortBugReportItem? item)
    {
        if (item is null)
        {
            return false;
        }
        bool isAuto = item.IsAutonomous || IsAutonomousOrigin(item.Origin) || IsLegacyAutomatedSmokeNote(item.PlayerNote);
        if (!isAuto)
        {
            return false;
        }
        return !item.RequiresUserInspection || string.IsNullOrWhiteSpace(item.InspectionReason);
    }

    public static string NormalizeStatus(string? status) => (status ?? "").Trim().ToLowerInvariant() switch
    {
        "pinned" or "pin" => "pinned",
        "archived" or "archive" or "closed" => "archived",
        _ => "open"
    };

    public static string FormatStatusDisplay(string? status) => NormalizeStatus(status) switch
    {
        "pinned" => "Pinned",
        "archived" => "Archived",
        _ => ""
    };

    public static List<PortBugReportItem> ScanAndUnpackReports(string? portDir, string? gameTitle = null)
    {
        var items = new List<PortBugReportItem>();
        if (string.IsNullOrWhiteSpace(portDir) || !Directory.Exists(portDir))
        {
            return items;
        }

        string reportsDir = Path.Combine(portDir, "userdata", "reports");
        if (!Directory.Exists(reportsDir))
        {
            return items;
        }

        string unpackedRoot = Path.Combine(reportsDir, "unpacked");
        string archivedDir = Path.Combine(reportsDir, ArchivedDirName);
        string archivedUnpackedRoot = Path.Combine(archivedDir, "unpacked");
        string indexPath = Path.Combine(reportsDir, IndexFileName);
        Dictionary<string, string> statusMap = LoadStatusMap(indexPath);
        string gameSlug = SlugifyGameTitle(!string.IsNullOrWhiteSpace(gameTitle)
            ? gameTitle
            : Path.GetFileName(portDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
        MigrateLegacyReportNames(reportsDir, unpackedRoot, indexPath, statusMap, gameSlug);
        var zipById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (string zipPath in Directory.EnumerateFiles(reportsDir, "*.zip", SearchOption.TopDirectoryOnly))
            {
                string id = Path.GetFileNameWithoutExtension(zipPath);
                if (string.IsNullOrWhiteSpace(id)) continue;
                zipById[id] = zipPath;
                EnsureUnpacked(zipPath, Path.Combine(unpackedRoot, id));
            }
        }
        catch
        {
        }

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (Directory.Exists(unpackedRoot))
        {
            try
            {
                foreach (string dir in Directory.EnumerateDirectories(unpackedRoot))
                {
                    string id = Path.GetFileName(dir);
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    zipById.TryGetValue(id, out string? zipPath);
                    PortBugReportItem item = ParseReportDirectory(id, dir, zipPath, statusMap);
                    item.PcPortDir = portDir;
                    if (ShouldAutoPurge(item))
                    {
                        DeleteReport(item);
                        continue;
                    }
                    if (string.Equals(item.Status, "archived", StringComparison.OrdinalIgnoreCase))
                    {
                        ArchiveReport(item);
                        continue;
                    }
                    if (seenIds.Add(id))
                    {
                        items.Add(item);
                    }
                }
            }
            catch
            {
            }
        }

        if (Directory.Exists(archivedDir))
        {
            var archivedZipById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (string zipPath in Directory.EnumerateFiles(archivedDir, "*.zip", SearchOption.TopDirectoryOnly))
                {
                    string id = Path.GetFileNameWithoutExtension(zipPath);
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    archivedZipById[id] = zipPath;
                    EnsureUnpacked(zipPath, Path.Combine(archivedUnpackedRoot, id));
                }
            }
            catch
            {
            }

            if (Directory.Exists(archivedUnpackedRoot))
            {
                try
                {
                    foreach (string dir in Directory.EnumerateDirectories(archivedUnpackedRoot))
                    {
                        string id = Path.GetFileName(dir);
                        if (string.IsNullOrWhiteSpace(id)) continue;
                        archivedZipById.TryGetValue(id, out string? zipPath);
                        PortBugReportItem item = ParseReportDirectory(id, dir, zipPath, statusMap);
                        item.PcPortDir = portDir;
                        item.Status = "archived";
                        if (ShouldAutoPurge(item))
                        {
                            DeleteReport(item);
                            continue;
                        }
                        if (seenIds.Add(id))
                        {
                            items.Add(item);
                        }
                    }
                }
                catch
                {
                }
            }
        }

        items.Sort((a, b) =>
        {
            int cmp = StatusPriority(a.Status).CompareTo(StatusPriority(b.Status));
            if (cmp != 0) return cmp;
            return b.SortUtc.CompareTo(a.SortUtc);
        });

        return items;
    }

    public static List<PortBugReportItem> ScanAllProjects(IReadOnlyList<ResolvedProjectRecord> projects)
    {
        var all = new List<PortBugReportItem>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (ResolvedProjectRecord p in projects)
        {
            string? portDir = !string.IsNullOrWhiteSpace(p.PcPortDir) ? p.PcPortDir : p.Slots.Port;
            if (string.IsNullOrWhiteSpace(portDir) || !Directory.Exists(portDir))
            {
                continue;
            }
            string normDir;
            try
            {
                normDir = Path.GetFullPath(portDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                continue;
            }
            if (!seenDirs.Add(normDir))
            {
                continue;
            }

            List<PortBugReportItem> items = ScanAndUnpackReports(normDir, p.Title);
            foreach (PortBugReportItem item in items)
            {
                item.GameTitle = p.Title;
                item.Platform = p.Platform;
                item.PcPortDir = normDir;
                item.SemanticDir = p.SemanticDir;
                all.Add(item);
            }
        }

        all.Sort((a, b) =>
        {
            int cmp = StatusPriority(a.Status).CompareTo(StatusPriority(b.Status));
            if (cmp != 0) return cmp;
            return b.SortUtc.CompareTo(a.SortUtc);
        });
        return all;
    }

    public static void SetStatus(string? portDir, string reportId, string status)
    {
        if (string.IsNullOrWhiteSpace(portDir) || string.IsNullOrWhiteSpace(reportId))
        {
            return;
        }

        string norm = NormalizeStatus(status);
        if (norm == "archived")
        {
            MoveReportBetweenActiveAndArchive(portDir, reportId, toArchive: true);
            return;
        }

        string archivedZip = Path.Combine(portDir, "userdata", "reports", ArchivedDirName, reportId + ".zip");
        string archivedUnpacked = Path.Combine(portDir, "userdata", "reports", ArchivedDirName, "unpacked", reportId);
        if (File.Exists(archivedZip) || Directory.Exists(archivedUnpacked))
        {
            MoveReportBetweenActiveAndArchive(portDir, reportId, toArchive: false);
        }

        string reportsDir = Path.Combine(portDir, "userdata", "reports");
        Directory.CreateDirectory(reportsDir);
        string indexPath = Path.Combine(reportsDir, IndexFileName);
        Dictionary<string, string> map = LoadStatusMap(indexPath);
        map[reportId] = norm;
        SaveStatusMap(indexPath, map);
    }

    public static bool ArchiveReport(PortBugReportItem? report)
    {
        if (report is null || string.IsNullOrWhiteSpace(report.Id))
        {
            return false;
        }
        string? portDir = !string.IsNullOrWhiteSpace(report.PcPortDir)
            ? report.PcPortDir
            : ResolvePortDirFromReportsDir(ResolveReportsDir(report));
        if (string.IsNullOrWhiteSpace(portDir))
        {
            return false;
        }
        return MoveReportBetweenActiveAndArchive(portDir, report.Id, toArchive: true, itemToUpdate: report);
    }

    public static bool UnarchiveReport(PortBugReportItem? report)
    {
        if (report is null || string.IsNullOrWhiteSpace(report.Id))
        {
            return false;
        }
        string? portDir = !string.IsNullOrWhiteSpace(report.PcPortDir)
            ? report.PcPortDir
            : ResolvePortDirFromReportsDir(ResolveReportsDir(report));
        if (string.IsNullOrWhiteSpace(portDir))
        {
            return false;
        }
        return MoveReportBetweenActiveAndArchive(portDir, report.Id, toArchive: false, itemToUpdate: report);
    }

    public static (long TotalBytes, int ReportCount) GetArchiveStats(IReadOnlyList<ResolvedProjectRecord> projects)
    {
        long totalBytes = 0;
        int totalReports = 0;
        foreach (string portDir in EnumerateDistinctPortDirs(projects))
        {
            string archivedDir = Path.Combine(portDir, "userdata", "reports", ArchivedDirName);
            (long bytes, int count) = MeasureArchiveDir(archivedDir);
            totalBytes += bytes;
            totalReports += count;
        }
        return (totalBytes, totalReports);
    }

    public static (int ClearedReports, long FreedBytes, int FailedCount) ClearAllArchives(IReadOnlyList<ResolvedProjectRecord> projects)
    {
        int clearedReports = 0;
        long freedBytes = 0;
        int failedCount = 0;

        foreach (string portDir in EnumerateDistinctPortDirs(projects))
        {
            string reportsDir = Path.Combine(portDir, "userdata", "reports");
            string archivedDir = Path.Combine(reportsDir, ArchivedDirName);
            (long bytes, int count) = MeasureArchiveDir(archivedDir);

            bool deletedOk = true;
            if (Directory.Exists(archivedDir))
            {
                deletedOk = ForceDeleteDirectory(archivedDir);
            }

            if (deletedOk)
            {
                clearedReports += count;
                freedBytes += bytes;
                RemoveArchivedKeysFromIndex(reportsDir);
            }
            else
            {
                failedCount += Math.Max(1, count);
            }
        }

        return (clearedReports, freedBytes, failedCount);
    }

    private static IEnumerable<string> EnumerateDistinctPortDirs(IReadOnlyList<ResolvedProjectRecord> projects)
    {
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ResolvedProjectRecord p in projects)
        {
            string? portDir = !string.IsNullOrWhiteSpace(p.PcPortDir) ? p.PcPortDir : p.Slots.Port;
            if (string.IsNullOrWhiteSpace(portDir) || !Directory.Exists(portDir)) continue;
            string normDir;
            try
            {
                normDir = Path.GetFullPath(portDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                continue;
            }
            if (seenDirs.Add(normDir))
            {
                yield return normDir;
            }
        }
    }

    private static (long Bytes, int Count) MeasureArchiveDir(string archivedDir)
    {
        if (string.IsNullOrWhiteSpace(archivedDir) || !Directory.Exists(archivedDir))
        {
            return (0, 0);
        }

        long bytes = 0;
        try
        {
            foreach (string file in Directory.EnumerateFiles(archivedDir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    bytes += new FileInfo(file).Length;
                }
                catch
                {
                }
            }
        }
        catch
        {
        }

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (string zip in Directory.EnumerateFiles(archivedDir, "*.zip", SearchOption.TopDirectoryOnly))
            {
                string id = Path.GetFileNameWithoutExtension(zip);
                if (!string.IsNullOrWhiteSpace(id)) ids.Add(id);
            }
        }
        catch
        {
        }

        string archivedUnpacked = Path.Combine(archivedDir, "unpacked");
        if (Directory.Exists(archivedUnpacked))
        {
            try
            {
                foreach (string dir in Directory.EnumerateDirectories(archivedUnpacked))
                {
                    string id = Path.GetFileName(dir);
                    if (!string.IsNullOrWhiteSpace(id)) ids.Add(id);
                }
            }
            catch
            {
            }
        }

        return (bytes, ids.Count);
    }

    private static void RemoveArchivedKeysFromIndex(string reportsDir)
    {
        try
        {
            string indexPath = Path.Combine(reportsDir, IndexFileName);
            if (!File.Exists(indexPath)) return;
            Dictionary<string, string> map = LoadStatusMap(indexPath);
            bool changed = false;
            foreach (var kv in map.ToList())
            {
                if (string.Equals(NormalizeStatus(kv.Value), "archived", StringComparison.OrdinalIgnoreCase))
                {
                    map.Remove(kv.Key);
                    changed = true;
                }
            }
            if (map.Count == 0)
            {
                ForceDeleteFile(indexPath);
            }
            else if (changed)
            {
                SaveStatusMap(indexPath, map);
            }
        }
        catch
        {
        }
    }

    private static bool MoveReportBetweenActiveAndArchive(
        string portDir,
        string reportId,
        bool toArchive,
        PortBugReportItem? itemToUpdate = null)
    {
        if (string.IsNullOrWhiteSpace(portDir) || string.IsNullOrWhiteSpace(reportId))
        {
            return false;
        }

        string reportsDir = Path.Combine(portDir, "userdata", "reports");
        string activeUnpackedRoot = Path.Combine(reportsDir, "unpacked");
        string archivedDir = Path.Combine(reportsDir, ArchivedDirName);
        string archivedUnpackedRoot = Path.Combine(archivedDir, "unpacked");

        string activeZip = Path.Combine(reportsDir, reportId + ".zip");
        string activeUnpacked = Path.Combine(activeUnpackedRoot, reportId);
        string archivedZip = Path.Combine(archivedDir, reportId + ".zip");
        string archivedUnpacked = Path.Combine(archivedUnpackedRoot, reportId);

        bool zipMoved = true;
        bool dirMoved = true;

        if (toArchive)
        {
            Directory.CreateDirectory(archivedDir);
            string? srcZip = File.Exists(activeZip)
                ? activeZip
                : (!string.IsNullOrWhiteSpace(itemToUpdate?.ZipPath) && File.Exists(itemToUpdate.ZipPath) && !IsPathUnder(itemToUpdate.ZipPath, archivedDir)
                    ? itemToUpdate.ZipPath
                    : null);
            if (!string.IsNullOrWhiteSpace(srcZip))
            {
                zipMoved = MoveFileRobust(srcZip, archivedZip);
            }

            string? srcDir = Directory.Exists(activeUnpacked)
                ? activeUnpacked
                : (!string.IsNullOrWhiteSpace(itemToUpdate?.UnpackedDir) && Directory.Exists(itemToUpdate.UnpackedDir) && !IsPathUnder(itemToUpdate.UnpackedDir, archivedDir)
                    ? itemToUpdate.UnpackedDir
                    : null);
            if (!string.IsNullOrWhiteSpace(srcDir))
            {
                dirMoved = MoveDirectoryRobust(srcDir, archivedUnpacked);
            }

            try
            {
                if (Directory.Exists(activeUnpackedRoot) && !Directory.EnumerateFileSystemEntries(activeUnpackedRoot).Any())
                {
                    ForceDeleteDirectory(activeUnpackedRoot);
                }
            }
            catch
            {
            }

            if (itemToUpdate is not null)
            {
                itemToUpdate.Status = "archived";
                if (File.Exists(archivedZip)) itemToUpdate.ZipPath = archivedZip;
                if (Directory.Exists(archivedUnpacked))
                {
                    RebaseReportDirectory(itemToUpdate, archivedUnpacked);
                }
            }
        }
        else
        {
            Directory.CreateDirectory(reportsDir);
            string? srcZip = File.Exists(archivedZip)
                ? archivedZip
                : (!string.IsNullOrWhiteSpace(itemToUpdate?.ZipPath) && File.Exists(itemToUpdate.ZipPath) && IsPathUnder(itemToUpdate.ZipPath, archivedDir)
                    ? itemToUpdate.ZipPath
                    : null);
            if (!string.IsNullOrWhiteSpace(srcZip))
            {
                zipMoved = MoveFileRobust(srcZip, activeZip);
            }

            string? srcDir = Directory.Exists(archivedUnpacked)
                ? archivedUnpacked
                : (!string.IsNullOrWhiteSpace(itemToUpdate?.UnpackedDir) && Directory.Exists(itemToUpdate.UnpackedDir) && IsPathUnder(itemToUpdate.UnpackedDir, archivedDir)
                    ? itemToUpdate.UnpackedDir
                    : null);
            if (!string.IsNullOrWhiteSpace(srcDir))
            {
                dirMoved = MoveDirectoryRobust(srcDir, activeUnpacked);
            }

            CleanupEmptyArchiveDirs(archivedDir);

            if (itemToUpdate is not null)
            {
                itemToUpdate.Status = "open";
                if (File.Exists(activeZip)) itemToUpdate.ZipPath = activeZip;
                if (Directory.Exists(activeUnpacked))
                {
                    RebaseReportDirectory(itemToUpdate, activeUnpacked);
                }
            }
        }

        string indexPath = Path.Combine(reportsDir, IndexFileName);
        Dictionary<string, string> map = LoadStatusMap(indexPath);
        map[reportId] = toArchive ? "archived" : "open";
        SaveStatusMap(indexPath, map);

        return zipMoved && dirMoved;
    }

    private static void RebaseReportDirectory(PortBugReportItem item, string newUnpackedDir)
    {
        string oldDir = item.UnpackedDir;
        item.UnpackedDir = newUnpackedDir;
        if (!string.IsNullOrWhiteSpace(item.ScreenshotPath))
        {
            string rel = !string.IsNullOrWhiteSpace(oldDir)
                ? Path.GetRelativePath(oldDir, item.ScreenshotPath)
                : Path.GetFileName(item.ScreenshotPath);
            string cand = Path.Combine(newUnpackedDir, rel);
            if (File.Exists(cand)) item.ScreenshotPath = cand;
        }
        if (!string.IsNullOrWhiteSpace(item.AudioPath))
        {
            string rel = !string.IsNullOrWhiteSpace(oldDir)
                ? Path.GetRelativePath(oldDir, item.AudioPath)
                : Path.GetFileName(item.AudioPath);
            string cand = Path.Combine(newUnpackedDir, rel);
            if (File.Exists(cand)) item.AudioPath = cand;
        }
    }

    private static void CleanupEmptyArchiveDirs(string archivedDir)
    {
        try
        {
            string archivedUnpackedRoot = Path.Combine(archivedDir, "unpacked");
            if (Directory.Exists(archivedUnpackedRoot) && !Directory.EnumerateFileSystemEntries(archivedUnpackedRoot).Any())
            {
                ForceDeleteDirectory(archivedUnpackedRoot);
            }
            if (Directory.Exists(archivedDir) && !Directory.EnumerateFileSystemEntries(archivedDir).Any())
            {
                ForceDeleteDirectory(archivedDir);
            }
        }
        catch
        {
        }
    }

    private static bool IsPathUnder(string path, string rootDir)
    {
        try
        {
            string fullPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fullRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string? ResolvePortDirFromReportsDir(string? reportsDir)
    {
        if (string.IsNullOrWhiteSpace(reportsDir)) return null;
        string? userdata = Path.GetDirectoryName(reportsDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(userdata)) return null;
        return Path.GetDirectoryName(userdata);
    }

    private static bool MoveFileRobust(string src, string dst)
    {
        if (string.IsNullOrWhiteSpace(src) || !File.Exists(src)) return true;
        try
        {
            if (string.Equals(Path.GetFullPath(src), Path.GetFullPath(dst), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            string? parent = Path.GetDirectoryName(dst);
            if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);
            ForceDeleteFile(dst);
            try
            {
                File.Move(src, dst);
                return File.Exists(dst);
            }
            catch
            {
                File.Copy(src, dst, overwrite: true);
                File.SetLastWriteTimeUtc(dst, File.GetLastWriteTimeUtc(src));
                ForceDeleteFile(src);
                return File.Exists(dst);
            }
        }
        catch
        {
            return false;
        }
    }

    private static bool MoveDirectoryRobust(string srcDir, string dstDir)
    {
        if (string.IsNullOrWhiteSpace(srcDir) || !Directory.Exists(srcDir)) return true;
        try
        {
            if (string.Equals(Path.GetFullPath(srcDir), Path.GetFullPath(dstDir), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            string? parent = Path.GetDirectoryName(dstDir);
            if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);
            ForceDeleteDirectory(dstDir);
            try
            {
                Directory.Move(srcDir, dstDir);
                return Directory.Exists(dstDir);
            }
            catch
            {
                NormalizeAttributesRecursive(srcDir);
                CopyDirectoryRecursive(srcDir, dstDir);
                ForceDeleteDirectory(srcDir);
                return Directory.Exists(dstDir);
            }
        }
        catch
        {
            return false;
        }
    }

    private static void CopyDirectoryRecursive(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (string file in Directory.EnumerateFiles(srcDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(srcDir, file);
            string dest = Path.Combine(dstDir, rel);
            string? parent = Path.GetDirectoryName(dest);
            if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);
            File.Copy(file, dest, overwrite: true);
            File.SetLastWriteTimeUtc(dest, File.GetLastWriteTimeUtc(file));
        }
    }

    public static bool DeleteReport(PortBugReportItem? report)
    {
        if (report is null || string.IsNullOrWhiteSpace(report.Id))
        {
            return false;
        }

        string? reportsDir = ResolveReportsDir(report);

        var zipCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(report.ZipPath))
        {
            zipCandidates.Add(report.ZipPath);
        }
        if (!string.IsNullOrWhiteSpace(reportsDir))
        {
            zipCandidates.Add(Path.Combine(reportsDir, report.Id + ".zip"));
            zipCandidates.Add(Path.Combine(reportsDir, ArchivedDirName, report.Id + ".zip"));
        }

        var unpackedCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(report.UnpackedDir))
        {
            unpackedCandidates.Add(report.UnpackedDir);
        }
        if (!string.IsNullOrWhiteSpace(reportsDir))
        {
            unpackedCandidates.Add(Path.Combine(reportsDir, "unpacked", report.Id));
            unpackedCandidates.Add(Path.Combine(reportsDir, ArchivedDirName, "unpacked", report.Id));
        }

        bool allDeleted = true;
        foreach (string zipPath in zipCandidates)
        {
            if (!ForceDeleteFile(zipPath))
            {
                allDeleted = false;
            }
        }
        foreach (string unpackedDir in unpackedCandidates)
        {
            if (!ForceDeleteDirectory(unpackedDir))
            {
                allDeleted = false;
            }
        }

        if (!string.IsNullOrWhiteSpace(reportsDir))
        {
            CleanupReportsDirectory(reportsDir, report.Id);
        }

        return allDeleted
            && zipCandidates.All(p => !File.Exists(p))
            && unpackedCandidates.All(d => !Directory.Exists(d));
    }

    private static string? ResolveReportsDir(PortBugReportItem report)
    {
        if (!string.IsNullOrWhiteSpace(report.PcPortDir))
        {
            return Path.Combine(report.PcPortDir, "userdata", "reports");
        }
        if (!string.IsNullOrWhiteSpace(report.ZipPath))
        {
            string? dir = Path.GetDirectoryName(report.ZipPath);
            if (!string.IsNullOrEmpty(dir)
                && string.Equals(Path.GetFileName(dir), ArchivedDirName, StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetDirectoryName(dir);
            }
            return dir;
        }
        if (!string.IsNullOrWhiteSpace(report.UnpackedDir))
        {
            string? unpackedRoot = Path.GetDirectoryName(report.UnpackedDir);
            if (!string.IsNullOrEmpty(unpackedRoot)
                && string.Equals(Path.GetFileName(unpackedRoot), "unpacked", StringComparison.OrdinalIgnoreCase))
            {
                string? container = Path.GetDirectoryName(unpackedRoot);
                if (!string.IsNullOrEmpty(container)
                    && string.Equals(Path.GetFileName(container), ArchivedDirName, StringComparison.OrdinalIgnoreCase))
                {
                    return Path.GetDirectoryName(container);
                }
                return container;
            }
        }
        return null;
    }

    private static bool ForceDeleteFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return true;
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                FileAttributes attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                }
                File.Delete(path);
            }
            catch
            {
            }

            if (!File.Exists(path))
            {
                return true;
            }
            if (attempt == 0)
            {
                Thread.Sleep(50);
            }
        }

        return !File.Exists(path);
    }

    private static bool ForceDeleteDirectory(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            return true;
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                NormalizeAttributesRecursive(dir);
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
            }

            if (!Directory.Exists(dir))
            {
                return true;
            }
            if (attempt == 0)
            {
                Thread.Sleep(50);
            }
        }

        return !Directory.Exists(dir);
    }

    private static void NormalizeAttributesRecursive(string rootDir)
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(rootDir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
                catch
                {
                }
            }
            foreach (string subDir in Directory.EnumerateDirectories(rootDir, "*", SearchOption.AllDirectories).Reverse())
            {
                try
                {
                    File.SetAttributes(subDir, FileAttributes.Normal);
                }
                catch
                {
                }
            }
            File.SetAttributes(rootDir, FileAttributes.Normal);
        }
        catch
        {
        }
    }

    private static void CleanupReportsDirectory(string reportsDir, string deletedReportId)
    {
        try
        {
            string unpackedRoot = Path.Combine(reportsDir, "unpacked");
            if (Directory.Exists(unpackedRoot) && !Directory.EnumerateFileSystemEntries(unpackedRoot).Any())
            {
                ForceDeleteDirectory(unpackedRoot);
            }
            CleanupEmptyArchiveDirs(Path.Combine(reportsDir, ArchivedDirName));
        }
        catch
        {
        }

        try
        {
            string indexPath = Path.Combine(reportsDir, IndexFileName);
            string tmpPath = indexPath + ".tmp";
            ForceDeleteFile(tmpPath);

            if (!File.Exists(indexPath))
            {
                return;
            }

            Dictionary<string, string> map = LoadStatusMap(indexPath);
            bool changed = map.Remove(deletedReportId);
            string unpackedRoot = Path.Combine(reportsDir, "unpacked");
            string archivedDir = Path.Combine(reportsDir, ArchivedDirName);
            string archivedUnpacked = Path.Combine(archivedDir, "unpacked");
            foreach (string key in map.Keys.ToList())
            {
                string keyZip = Path.Combine(reportsDir, key + ".zip");
                string keyUnpacked = Path.Combine(unpackedRoot, key);
                string keyArchZip = Path.Combine(archivedDir, key + ".zip");
                string keyArchUnpacked = Path.Combine(archivedUnpacked, key);
                if (!File.Exists(keyZip)
                    && !Directory.Exists(keyUnpacked)
                    && !File.Exists(keyArchZip)
                    && !Directory.Exists(keyArchUnpacked))
                {
                    map.Remove(key);
                    changed = true;
                }
            }

            if (map.Count == 0)
            {
                ForceDeleteFile(indexPath);
            }
            else if (changed)
            {
                SaveStatusMap(indexPath, map);
            }
        }
        catch
        {
        }
    }

    public static string BuildPromptForReport(
        string gameTitle,
        string platform,
        string? pcPortDir,
        string? semanticDir,
        PortBugReportItem report)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Bug Report Investigation — {gameTitle} ({platform.ToUpperInvariant()})");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(pcPortDir))
        {
            sb.AppendLine($"- **PC Port:** `{pcPortDir}`");
        }
        if (!string.IsNullOrWhiteSpace(semanticDir))
        {
            sb.AppendLine($"- **Semantic Decomp:** `{semanticDir}`");
        }
        sb.AppendLine($"- **Unpacked Report Folder:** `{report.UnpackedDir}`");
        sb.AppendLine($"- **Report ID:** `{report.Id}`");
        if (!string.IsNullOrWhiteSpace(report.Timestamp) || !string.IsNullOrWhiteSpace(report.VBlank))
        {
            sb.AppendLine($"- **Captured:** {report.Timestamp}{(string.IsNullOrWhiteSpace(report.VBlank) ? "" : $" (VBlank {report.VBlank})")}");
        }
        if (!string.IsNullOrWhiteSpace(report.SystemSummary))
        {
            sb.AppendLine($"- **System:** {report.SystemSummary}");
        }
        if (report.IsAutonomous)
        {
            sb.AppendLine(report.RequiresUserInspection
                ? "- **Origin:** Autonomous (requires user inspection)"
                : "- **Origin:** Autonomous");
            if (!string.IsNullOrWhiteSpace(report.InspectionReason))
            {
                sb.AppendLine($"- **Why Inspection Is Needed:** {report.InspectionReason.Trim()}");
            }
        }
        sb.AppendLine();
        sb.AppendLine(report.IsAutonomous ? "## Autonomous Report Note" : "## Player Note");
        sb.AppendLine(string.IsNullOrWhiteSpace(report.PlayerNote) ? "(No note recorded)" : report.PlayerNote.Trim());

        if (!string.IsNullOrWhiteSpace(report.UnpackedDir) && Directory.Exists(report.UnpackedDir))
        {
            string sysPath = Path.Combine(report.UnpackedDir, "system.txt");
            string[] sysLines = ReadCleanExcerpt(sysPath, maxLines: 35, takeTail: false, skipLdPreloadNoise: false);
            if (sysLines.Length > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## System & Environment (system.txt)");
                foreach (string l in sysLines) sb.AppendLine(l);
            }

            string diagPath = Path.Combine(report.UnpackedDir, "launch_diagnostics.txt");
            string[] diagLines = ReadCleanExcerpt(diagPath, maxLines: 55, takeTail: false, skipLdPreloadNoise: true);
            if (diagLines.Length > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## Launch Diagnostics (launch_diagnostics.txt)");
                foreach (string l in diagLines) sb.AppendLine(l);
            }

            string portLogPath = Path.Combine(report.UnpackedDir, "port.log");
            string[] portLogLines = ReadCleanExcerpt(portLogPath, maxLines: 35, takeTail: true, skipLdPreloadNoise: true);
            var crashLogSections = new List<(string RelPath, string[] Lines)>();
            foreach (string rel in report.Files.Where(f => f.StartsWith("crash_logs/", StringComparison.OrdinalIgnoreCase)).Take(2))
            {
                string fullCrash = Path.Combine(report.UnpackedDir, rel);
                string[] cLines = ReadCleanExcerpt(fullCrash, maxLines: 30, takeTail: true, skipLdPreloadNoise: true);
                if (cLines.Length > 0) crashLogSections.Add((rel, cLines));
            }

            if (portLogLines.Length > 0 || crashLogSections.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## Log & Crash Excerpts");
                if (portLogLines.Length > 0)
                {
                    sb.AppendLine("### port.log (tail)");
                    foreach (string l in portLogLines) sb.AppendLine(l);
                }
                foreach (var (rel, lines) in crashLogSections)
                {
                    sb.AppendLine($"### {rel} (tail)");
                    foreach (string l in lines) sb.AppendLine(l);
                }
            }
        }

        sb.AppendLine();
        sb.AppendLine("## Captured Files (Read Directly From Disk)");
        if (report.Files.Count == 0)
        {
            sb.AppendLine("- (None found)");
        }
        else
        {
            foreach (string file in report.Files)
            {
                sb.AppendLine($"- `{Path.Combine(report.UnpackedDir, file)}`");
            }
        }
        sb.AppendLine();
        sb.AppendLine("## Request");
        sb.AppendLine("Please inspect the unpacked report files directly (`note.txt`, `system.txt`, `launch_diagnostics.txt`, `port.log`, `crash_logs/*`, `settings.json`, `state.json`, `screenshot.jpg`/`screenshot.png`, audio if needed), diagnose the root cause(s) in the PC port (and semantic decomp if relevant), fix them cleanly, rebuild the port executable, and apply any generalizable safeguard/standard updates in Golem too.");
        return sb.ToString();
    }

    private static string[] ReadCleanExcerpt(string path, int maxLines, bool takeTail, bool skipLdPreloadNoise)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return [];
            IEnumerable<string> lines = File.ReadLines(path)
                .Select(l => l.TrimEnd())
                .Where(l => !string.IsNullOrWhiteSpace(l));
            if (skipLdPreloadNoise)
            {
                lines = lines.Where(l => !l.Contains("gameoverlayrenderer.so", StringComparison.OrdinalIgnoreCase)
                                      && !l.Contains("ld.so: object", StringComparison.OrdinalIgnoreCase));
            }
            return takeTail ? lines.TakeLast(maxLines).ToArray() : lines.Take(maxLines).ToArray();
        }
        catch
        {
            return [];
        }
    }

    private static string ComputeStaticSettingsHash(PortBugReportItem report)
    {
        try
        {
            string settingsPath = Path.Combine(report.UnpackedDir, "settings.json");
            if (!File.Exists(settingsPath)) return "";
            byte[] hash = SHA256.HashData(File.ReadAllBytes(settingsPath));
            return Convert.ToHexString(hash);
        }
        catch
        {
            return "";
        }
    }

    private static string ComputeStaticSystemHash(PortBugReportItem report)
    {
        try
        {
            string sysPath = Path.Combine(report.UnpackedDir, "system.txt");
            if (!File.Exists(sysPath)) return "";
            var lines = File.ReadAllLines(sysPath)
                .Where(l => !l.StartsWith("Frames:", StringComparison.OrdinalIgnoreCase)
                         && !l.StartsWith("Display Lists:", StringComparison.OrdinalIgnoreCase)
                         && !l.StartsWith("VBlank:", StringComparison.OrdinalIgnoreCase)
                         && !l.StartsWith("Audio Buffers:", StringComparison.OrdinalIgnoreCase));
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", lines)));
            return Convert.ToHexString(hash);
        }
        catch
        {
            return "";
        }
    }

    public static string BuildPromptForSelectedReports(IReadOnlyList<PortBugReportItem> selectedReports)
    {
        if (selectedReports.Count == 0)
        {
            return "No bug reports selected.";
        }
        if (selectedReports.Count == 1)
        {
            PortBugReportItem single = selectedReports[0];
            return BuildPromptForReport(single.GameTitle, single.Platform, single.PcPortDir, single.SemanticDir, single);
        }

        string[] distinctGames = selectedReports
            .Select(r => r.GameTitle)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        bool singleGame = distinctGames.Length <= 1;
        PortBugReportItem first = selectedReports[0];

        string[] roots = selectedReports
            .Select(r => string.IsNullOrWhiteSpace(r.UnpackedDir) ? "" : (Path.GetDirectoryName(r.UnpackedDir) ?? ""))
            .Where(d => !string.IsNullOrEmpty(d))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        string? commonRoot = roots.Length == 1 ? roots[0] : null;

        string firstSettingsHash = ComputeStaticSettingsHash(first);
        string firstSystemHash = ComputeStaticSystemHash(first);
        bool allSameSettings = !string.IsNullOrEmpty(firstSettingsHash)
            && selectedReports.All(r => string.Equals(ComputeStaticSettingsHash(r), firstSettingsHash, StringComparison.Ordinal));
        bool allSameSystem = !string.IsNullOrEmpty(firstSystemHash)
            && selectedReports.All(r => string.Equals(ComputeStaticSystemHash(r), firstSystemHash, StringComparison.Ordinal));

        string FormatInspectPath(PortBugReportItem r, string file)
            => commonRoot is not null && !string.IsNullOrWhiteSpace(r.Id)
                ? $"`{r.Id}/{file}`"
                : $"`{Path.Combine(r.UnpackedDir, file)}`";

        var sb = new StringBuilder();
        if (singleGame)
        {
            string platLabel = string.IsNullOrWhiteSpace(first.Platform) ? "" : $" ({first.Platform.ToUpperInvariant()})";
            sb.AppendLine($"# Bug Reports ({selectedReports.Count}) — {first.GameTitle}{platLabel}");
            sb.AppendLine();
            if (!string.IsNullOrWhiteSpace(first.PcPortDir))
            {
                sb.AppendLine($"- **PC Port:** `{first.PcPortDir}`");
            }
            if (!string.IsNullOrWhiteSpace(first.SemanticDir))
            {
                sb.AppendLine($"- **Semantic Decomp:** `{first.SemanticDir}`");
            }
            if (!string.IsNullOrWhiteSpace(commonRoot))
            {
                sb.AppendLine($"- **Reports Root:** `{commonRoot}`");
            }

            var sharedRefs = new List<string>();
            if (allSameSettings && first.Files.Any(f => string.Equals(f, "settings.json", StringComparison.OrdinalIgnoreCase)))
            {
                sharedRefs.Add(FormatInspectPath(first, "settings.json"));
            }
            if (allSameSystem && first.Files.Any(f => string.Equals(f, "system.txt", StringComparison.OrdinalIgnoreCase)))
            {
                sharedRefs.Add(FormatInspectPath(first, "system.txt"));
            }
            if (sharedRefs.Count > 0)
            {
                sb.AppendLine($"- **Shared Context (identical across all {selectedReports.Count} tickets):** {string.Join(", ", sharedRefs)}");
            }
            if (allSameSystem && !string.IsNullOrWhiteSpace(first.SystemSummary))
            {
                sb.AppendLine($"- **System:** {first.SystemSummary}");
            }
            sb.AppendLine();
        }
        else
        {
            sb.AppendLine($"# Bug Reports ({selectedReports.Count} tickets across {distinctGames.Length} games)");
            sb.AppendLine();
            if (!string.IsNullOrWhiteSpace(commonRoot))
            {
                sb.AppendLine($"- **Reports Root:** `{commonRoot}`");
                sb.AppendLine();
            }
        }

        for (int i = 0; i < selectedReports.Count; i++)
        {
            PortBugReportItem r = selectedReports[i];
            string whenStr = string.IsNullOrWhiteSpace(r.Timestamp) ? "" : r.Timestamp;
            string vbStr = string.IsNullOrWhiteSpace(r.VBlank) ? "" : $"vb {r.VBlank}";
            string metaStr = string.Join(", ", new[] { whenStr, vbStr }.Where(s => !string.IsNullOrEmpty(s)));
            string metaParens = string.IsNullOrEmpty(metaStr) ? "" : $" ({metaStr})";

            if (singleGame)
            {
                sb.AppendLine($"{i + 1}. **`{r.Id}`**{metaParens}");
            }
            else
            {
                string platTag = string.IsNullOrWhiteSpace(r.Platform) ? "" : $" ({r.Platform.ToUpperInvariant()})";
                sb.AppendLine($"{i + 1}. **[{r.GameTitle}{platTag}] `{r.Id}`**{metaParens}");
                if (!string.IsNullOrWhiteSpace(r.PcPortDir))
                {
                    sb.AppendLine($"   - PC Port: `{r.PcPortDir}`");
                }
                if (!string.IsNullOrWhiteSpace(r.SemanticDir))
                {
                    sb.AppendLine($"   - Semantic Decomp: `{r.SemanticDir}`");
                }
            }

            bool hasInlineNote = !string.IsNullOrWhiteSpace(r.PlayerNote);
            if (r.IsAutonomous)
            {
                sb.AppendLine(r.RequiresUserInspection
                    ? "   - Origin: Autonomous (requires user inspection)"
                    : "   - Origin: Autonomous");
                if (!string.IsNullOrWhiteSpace(r.InspectionReason))
                {
                    sb.AppendLine($"   - Why Inspection Is Needed: {r.InspectionReason.Trim()}");
                }
            }
            sb.AppendLine($"   - Note: {(hasInlineNote ? r.PlayerNote.Trim() : "(No note recorded)")}");

            if (!allSameSystem && !string.IsNullOrWhiteSpace(r.SystemSummary))
            {
                sb.AppendLine($"   - System: {r.SystemSummary}");
            }

            var inspectList = new List<string>();
            foreach (string file in r.Files)
            {
                if (hasInlineNote && string.Equals(file, "note.txt", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (allSameSettings && string.Equals(file, "settings.json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (allSameSystem && string.Equals(file, "system.txt", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                inspectList.Add(FormatInspectPath(r, file));
            }
            if (inspectList.Count > 0)
            {
                sb.AppendLine($"   - Inspect: {string.Join(", ", inspectList)}");
            }
            if (!string.IsNullOrWhiteSpace(r.UnpackedDir) && Directory.Exists(r.UnpackedDir))
            {
                string[] diagExcerpt = ReadCleanExcerpt(Path.Combine(r.UnpackedDir, "launch_diagnostics.txt"), maxLines: 12, takeTail: false, skipLdPreloadNoise: true);
                if (diagExcerpt.Length > 0)
                {
                    sb.AppendLine($"   - Diagnostics: {string.Join(" | ", diagExcerpt)}");
                }
                string[] portTail = ReadCleanExcerpt(Path.Combine(r.UnpackedDir, "port.log"), maxLines: 8, takeTail: true, skipLdPreloadNoise: true);
                if (portTail.Length > 0)
                {
                    sb.AppendLine($"   - Log Tail: {string.Join(" | ", portTail)}");
                }
            }
            sb.AppendLine();
        }

        sb.AppendLine("## Request");
        sb.AppendLine(commonRoot is not null
            ? "Read the relative paths listed above under **Reports Root** (plus **Shared Context** once) directly from disk, diagnose and fix all listed issues in one sweep, rebuild the port executable(s), and add any generalizable safeguard/standard updates in Golem."
            : "Read the captured files listed above directly from disk, diagnose and fix all listed issues in one sweep, rebuild the port executable(s), and add any generalizable safeguard/standard updates in Golem.");
        return sb.ToString();
    }

    public static string BuildPromptForOpenReports(
        string gameTitle,
        string platform,
        string? pcPortDir,
        string? semanticDir,
        IReadOnlyList<PortBugReportItem> reports)
    {
        List<PortBugReportItem> active = reports
            .Where(r => r.Status is "open" or "pinned")
            .OrderByDescending(r => r.SortUtc)
            .ToList();

        if (active.Count == 0)
        {
            return $"No open bug reports found for {gameTitle}.";
        }
        if (active.Count == 1)
        {
            return BuildPromptForReport(gameTitle, platform, pcPortDir, semanticDir, active[0]);
        }

        var sb = new StringBuilder();
        sb.AppendLine($"# Open Bug Reports Triage ({active.Count}) — {gameTitle} ({platform.ToUpperInvariant()})");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(pcPortDir))
        {
            sb.AppendLine($"- **PC Port:** `{pcPortDir}`");
        }
        if (!string.IsNullOrWhiteSpace(semanticDir))
        {
            sb.AppendLine($"- **Semantic Decomp:** `{semanticDir}`");
        }
        sb.AppendLine();

        for (int i = 0; i < active.Count; i++)
        {
            PortBugReportItem r = active[i];
            string disp = FormatStatusDisplay(r.Status);
            sb.AppendLine(string.IsNullOrEmpty(disp) ? $"## {i + 1}. `{r.Id}`" : $"## {i + 1}. `{r.Id}` [{disp}]");
            sb.AppendLine($"- **Unpacked Folder:** `{r.UnpackedDir}`");
            if (!string.IsNullOrWhiteSpace(r.Timestamp) || !string.IsNullOrWhiteSpace(r.VBlank))
            {
                sb.AppendLine($"- **Captured:** {r.Timestamp}{(string.IsNullOrWhiteSpace(r.VBlank) ? "" : $" (VBlank {r.VBlank})")}");
            }
            if (!string.IsNullOrWhiteSpace(r.SystemSummary))
            {
                sb.AppendLine($"- **System:** {r.SystemSummary}");
            }
            if (r.IsAutonomous)
            {
                sb.AppendLine(r.RequiresUserInspection
                    ? "- **Origin:** Autonomous (requires user inspection)"
                    : "- **Origin:** Autonomous");
                if (!string.IsNullOrWhiteSpace(r.InspectionReason))
                {
                    sb.AppendLine($"- **Why Inspection Is Needed:** {r.InspectionReason.Trim()}");
                }
            }
            sb.AppendLine("- **Note:**");
            sb.AppendLine(string.IsNullOrWhiteSpace(r.PlayerNote) ? "  (No note recorded)" : r.PlayerNote.Trim());
            if (r.Files.Count > 0)
            {
                sb.AppendLine($"- **Files:** {string.Join(", ", r.Files.Select(f => $"`{f}`"))}");
            }
            sb.AppendLine();
        }

        sb.AppendLine("## Request");
        sb.AppendLine("Please inspect each unpacked bug report above directly from disk, diagnose the root causes across the PC port, implement clean fixes, rebuild the port executable, and ensure Golem prevents regressions for future ports.");
        return sb.ToString();
    }

    public static string BuildPromptForOpenReportsAcrossGames(IReadOnlyList<PortBugReportItem> reports)
    {
        List<PortBugReportItem> active = reports
            .Where(r => r.Status is "open" or "pinned")
            .OrderByDescending(r => r.SortUtc)
            .ToList();

        if (active.Count == 0)
        {
            return "No open bug reports found.";
        }
        if (active.Count == 1)
        {
            PortBugReportItem single = active[0];
            return BuildPromptForReport(single.GameTitle, single.Platform, single.PcPortDir, single.SemanticDir, single);
        }

        string[] distinctGames = active
            .Select(r => r.GameTitle)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (distinctGames.Length <= 1)
        {
            PortBugReportItem first = active[0];
            return BuildPromptForOpenReports(first.GameTitle, first.Platform, first.PcPortDir, first.SemanticDir, active);
        }

        var sb = new StringBuilder();
        sb.AppendLine($"# Open Bug Reports Triage ({active.Count} reports across {distinctGames.Length} games)");
        sb.AppendLine();

        for (int i = 0; i < active.Count; i++)
        {
            PortBugReportItem r = active[i];
            string disp = FormatStatusDisplay(r.Status);
            sb.AppendLine(string.IsNullOrEmpty(disp)
                ? $"## {i + 1}. [{r.GameTitle} ({r.Platform.ToUpperInvariant()})] `{r.Id}`"
                : $"## {i + 1}. [{r.GameTitle} ({r.Platform.ToUpperInvariant()})] `{r.Id}` — {disp}");
            if (!string.IsNullOrWhiteSpace(r.PcPortDir))
            {
                sb.AppendLine($"- **PC Port:** `{r.PcPortDir}`");
            }
            if (!string.IsNullOrWhiteSpace(r.SemanticDir))
            {
                sb.AppendLine($"- **Semantic Decomp:** `{r.SemanticDir}`");
            }
            sb.AppendLine($"- **Unpacked Folder:** `{r.UnpackedDir}`");
            if (!string.IsNullOrWhiteSpace(r.Timestamp) || !string.IsNullOrWhiteSpace(r.VBlank))
            {
                sb.AppendLine($"- **Captured:** {r.Timestamp}{(string.IsNullOrWhiteSpace(r.VBlank) ? "" : $" (VBlank {r.VBlank})")}");
            }
            if (!string.IsNullOrWhiteSpace(r.SystemSummary))
            {
                sb.AppendLine($"- **System:** {r.SystemSummary}");
            }
            if (r.IsAutonomous)
            {
                sb.AppendLine(r.RequiresUserInspection
                    ? "- **Origin:** Autonomous (requires user inspection)"
                    : "- **Origin:** Autonomous");
                if (!string.IsNullOrWhiteSpace(r.InspectionReason))
                {
                    sb.AppendLine($"- **Why Inspection Is Needed:** {r.InspectionReason.Trim()}");
                }
            }
            sb.AppendLine("- **Note:**");
            sb.AppendLine(string.IsNullOrWhiteSpace(r.PlayerNote) ? "  (No note recorded)" : r.PlayerNote.Trim());
            if (r.Files.Count > 0)
            {
                sb.AppendLine($"- **Files:** {string.Join(", ", r.Files.Select(f => $"`{f}`"))}");
            }
            sb.AppendLine();
        }

        sb.AppendLine("## Request");
        sb.AppendLine("Please inspect each unpacked bug report above directly from disk, diagnose the root causes across each affected PC port, implement clean fixes, rebuild the executables, and ensure Golem prevents regressions for future ports.");
        return sb.ToString();
    }

    private static void EnsureUnpacked(string zipPath, string targetDir)
    {
        try
        {
            string stampPath = Path.Combine(targetDir, StampFileName);
            DateTime zipWriteUtc = File.GetLastWriteTimeUtc(zipPath);
            if (Directory.Exists(targetDir) && File.Exists(stampPath)
                && File.GetLastWriteTimeUtc(stampPath) >= zipWriteUtc)
            {
                return;
            }

            Directory.CreateDirectory(targetDir);
            string fullRoot = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;

            using ZipArchive archive = ZipFile.OpenRead(zipPath);
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name))
                {
                    continue;
                }
                string destPath = Path.GetFullPath(Path.Combine(targetDir, entry.FullName));
                if (!destPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                string? parent = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }
                entry.ExtractToFile(destPath, overwrite: true);
            }

            File.WriteAllText(stampPath, zipWriteUtc.ToString("O") + "\n");
        }
        catch
        {
        }
    }

    private static PortBugReportItem ParseReportDirectory(
        string id,
        string dir,
        string? zipPath,
        IReadOnlyDictionary<string, string> statusMap)
    {
        string notePath = Path.Combine(dir, "note.txt");
        string systemPath = Path.Combine(dir, "system.txt");

        string noteRaw = SafeReadText(notePath);
        string sysRaw = SafeReadText(systemPath);
        (string ts, string vb, string playerNote, AutonomousReportMeta noteMeta) = ParseNoteTextWithMeta(noteRaw);
        AutonomousReportMeta stateMeta = TryReadStateJsonAutonomousMeta(dir);

        bool? explicitAuto = stateMeta.ExplicitAutonomous ?? noteMeta.ExplicitAutonomous;
        bool isAutonomous = explicitAuto ?? IsLegacyAutomatedSmokeNote(playerNote);
        bool requiresUserInspection = isAutonomous && (stateMeta.RequiresUserInspection ?? noteMeta.RequiresUserInspection ?? false);
        string inspectionReason = !string.IsNullOrWhiteSpace(stateMeta.InspectionReason)
            ? stateMeta.InspectionReason.Trim()
            : (!string.IsNullOrWhiteSpace(noteMeta.InspectionReason) ? noteMeta.InspectionReason.Trim() : "");
        string origin = isAutonomous ? "autonomous" : "player";

        string sysSummary = BuildSystemSummary(sysRaw);

        List<string> files = [];
        string? screenshot = null;
        string? audio = null;
        long unpackedBytes = 0;
        try
        {
            foreach (string f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                string name = Path.GetFileName(f);
                if (string.Equals(name, StampFileName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                try
                {
                    unpackedBytes += new FileInfo(f).Length;
                }
                catch
                {
                }
                string rel = Path.GetRelativePath(dir, f).Replace('\\', '/');
                files.Add(rel);
                if (screenshot is null && (rel.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                    || rel.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                    || rel.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                    || rel.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)))
                {
                    screenshot = f;
                }
                if (audio is null && rel.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
                {
                    audio = f;
                }
            }
            files.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (string preferredName in new[] { "screenshot.jpg", "screenshot.jpeg", "screenshot.png" })
            {
                string preferredShot = Path.Combine(dir, preferredName);
                if (File.Exists(preferredShot))
                {
                    screenshot = preferredShot;
                    break;
                }
            }
            string preferredAudio = Path.Combine(dir, "audio_last20s.wav");
            if (File.Exists(preferredAudio)) audio = preferredAudio;
        }
        catch
        {
        }

        DateTime sortUtc = Directory.GetCreationTimeUtc(dir);
        long zipBytes = 0;
        if (!string.IsNullOrWhiteSpace(zipPath) && File.Exists(zipPath))
        {
            sortUtc = File.GetLastWriteTimeUtc(zipPath);
            try
            {
                zipBytes = new FileInfo(zipPath).Length;
            }
            catch
            {
            }
        }
        if (string.IsNullOrWhiteSpace(ts))
        {
            ts = sortUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        }

        string status = statusMap.TryGetValue(id, out string? savedStatus)
            ? NormalizeStatus(savedStatus)
            : "open";
        (List<(string Label, string Value)> sysEntries, List<(string Label, string Value)> capEntries) =
            BuildStructuredEntries(sysRaw, ts, vb);

        return new PortBugReportItem
        {
            Id = id,
            Status = status,
            Timestamp = ts,
            VBlank = vb,
            PlayerNote = playerNote,
            NotePreview = MakePreview(playerNote),
            Origin = origin,
            IsAutonomous = isAutonomous,
            RequiresUserInspection = requiresUserInspection,
            InspectionReason = inspectionReason,
            SystemSummary = sysSummary,
            SystemRaw = sysRaw.Trim(),
            SystemEntries = sysEntries,
            CaptureEntries = capEntries,
            ZipPath = zipPath,
            ZipSizeBytes = zipBytes,
            UnpackedSizeBytes = unpackedBytes,
            UnpackedDir = dir,
            ScreenshotPath = screenshot,
            AudioPath = audio,
            Files = files,
            SortUtc = sortUtc
        };
    }

    public static string SlugifyGameTitle(string? titleOrFolder)
    {
        string raw = (titleOrFolder ?? "").Trim().ToLowerInvariant()
            .Replace("'", "", StringComparison.Ordinal)
            .Replace("\u2019", "", StringComparison.Ordinal);
        string cleaned = Regex.Replace(raw, @"[^a-z0-9]+", "_").Trim('_');
        return string.IsNullOrEmpty(cleaned) ? "game" : cleaned;
    }

    private static string Make5DigitCode(string seed)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        uint val = BitConverter.ToUInt32(hash, 0) % 100000u;
        return val.ToString("D5");
    }

    private static void MigrateLegacyReportNames(
        string reportsDir,
        string unpackedRoot,
        string indexPath,
        Dictionary<string, string> statusMap,
        string gameSlug)
    {
        bool statusDirty = false;
        try
        {
            var legacyZips = Directory.EnumerateFiles(reportsDir, "bug_report_*.zip", SearchOption.TopDirectoryOnly)
                .Concat(Directory.EnumerateFiles(reportsDir, "golem-br_*.zip", SearchOption.TopDirectoryOnly))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (string oldZip in legacyZips)
            {
                string oldId = Path.GetFileNameWithoutExtension(oldZip);
                string newId = $"golem_br-{gameSlug}-{Make5DigitCode(oldId)}";
                string newZip = Path.Combine(reportsDir, newId + ".zip");
                int attempt = 1;
                while (File.Exists(newZip) && attempt < 32)
                {
                    newId = $"golem_br-{gameSlug}-{Make5DigitCode($"{oldId}#{attempt++}")}";
                    newZip = Path.Combine(reportsDir, newId + ".zip");
                }
                if (File.Exists(newZip)) continue;

                File.Move(oldZip, newZip);

                string oldUnpacked = Path.Combine(unpackedRoot, oldId);
                string newUnpacked = Path.Combine(unpackedRoot, newId);
                if (Directory.Exists(oldUnpacked) && !Directory.Exists(newUnpacked))
                {
                    Directory.Move(oldUnpacked, newUnpacked);
                }

                if (statusMap.Remove(oldId, out string? oldStatus))
                {
                    statusMap[newId] = oldStatus;
                    statusDirty = true;
                }
            }
        }
        catch
        {
        }

        if (statusDirty)
        {
            SaveStatusMap(indexPath, statusMap);
        }
    }

    private readonly record struct AutonomousReportMeta(
        bool? ExplicitAutonomous,
        bool? RequiresUserInspection,
        string? InspectionReason);

    private static bool? ParseBoolFlag(string? value)
    {
        return (value ?? "").Trim().ToLowerInvariant() switch
        {
            "true" or "yes" or "1" => true,
            "false" or "no" or "0" => false,
            _ => null
        };
    }

    private static AutonomousReportMeta TryReadStateJsonAutonomousMeta(string dir)
    {
        string statePath = Path.Combine(dir, "state.json");
        if (!File.Exists(statePath))
        {
            return default;
        }

        try
        {
            JsonNode? root = JsonNode.Parse(File.ReadAllText(statePath));
            if (root is not JsonObject obj)
            {
                return default;
            }

            bool? explicitAuto = null;
            if (obj["origin"] is JsonValue originVal && originVal.TryGetValue(out string? originStr)
                && !string.IsNullOrWhiteSpace(originStr))
            {
                explicitAuto = IsAutonomousOrigin(originStr);
            }
            if (explicitAuto is null && obj["autonomous"] is JsonValue autoVal)
            {
                if (autoVal.TryGetValue(out bool autoBool))
                {
                    explicitAuto = autoBool;
                }
                else if (autoVal.TryGetValue(out string? autoStr))
                {
                    explicitAuto = ParseBoolFlag(autoStr);
                }
            }

            bool? reqInspect = null;
            if (obj["requires_user_inspection"] is JsonValue reqVal)
            {
                if (reqVal.TryGetValue(out bool reqBool))
                {
                    reqInspect = reqBool;
                }
                else if (reqVal.TryGetValue(out string? reqStr))
                {
                    reqInspect = ParseBoolFlag(reqStr);
                }
            }

            string? reason = null;
            if (obj["inspection_reason"] is JsonValue reasonVal && reasonVal.TryGetValue(out string? reasonStr))
            {
                reason = reasonStr;
            }

            return new AutonomousReportMeta(explicitAuto, reqInspect, reason);
        }
        catch
        {
            return default;
        }
    }

    private static (string Timestamp, string VBlank, string PlayerNote, AutonomousReportMeta Meta) ParseNoteTextWithMeta(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return ("", "", "", default);
        }

        string ts = "";
        string vb = "";
        bool? explicitAuto = null;
        bool? reqInspect = null;
        string? inspectionReason = null;
        var bodyLines = new List<string>();
        bool inPlayerNote = false;
        bool sawMarker = raw.Contains("--- Player Note ---", StringComparison.Ordinal);

        foreach (string line in raw.Replace("\r\n", "\n").Split('\n'))
        {
            if (sawMarker)
            {
                if (!inPlayerNote)
                {
                    if (line.StartsWith("Report ID:", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    else if (line.StartsWith("Timestamp:", StringComparison.OrdinalIgnoreCase))
                    {
                        ts = line["Timestamp:".Length..].Trim();
                    }
                    else if (line.StartsWith("VBlank:", StringComparison.OrdinalIgnoreCase))
                    {
                        vb = line["VBlank:".Length..].Trim();
                    }
                    else if (line.StartsWith("Origin:", StringComparison.OrdinalIgnoreCase))
                    {
                        string originStr = line["Origin:".Length..].Trim();
                        if (!string.IsNullOrWhiteSpace(originStr))
                        {
                            explicitAuto = IsAutonomousOrigin(originStr);
                        }
                    }
                    else if (line.StartsWith("Autonomous:", StringComparison.OrdinalIgnoreCase))
                    {
                        explicitAuto ??= ParseBoolFlag(line["Autonomous:".Length..]);
                    }
                    else if (line.StartsWith("Requires-User-Inspection:", StringComparison.OrdinalIgnoreCase))
                    {
                        reqInspect = ParseBoolFlag(line["Requires-User-Inspection:".Length..]);
                    }
                    else if (line.StartsWith("Requires User Inspection:", StringComparison.OrdinalIgnoreCase))
                    {
                        reqInspect = ParseBoolFlag(line["Requires User Inspection:".Length..]);
                    }
                    else if (line.StartsWith("Inspection-Reason:", StringComparison.OrdinalIgnoreCase))
                    {
                        inspectionReason = line["Inspection-Reason:".Length..].Trim();
                    }
                    else if (line.StartsWith("Inspection Reason:", StringComparison.OrdinalIgnoreCase))
                    {
                        inspectionReason = line["Inspection Reason:".Length..].Trim();
                    }
                    else if (line.Trim() == "--- Player Note ---")
                    {
                        inPlayerNote = true;
                    }
                    continue;
                }
                bodyLines.Add(line);
            }
            else
            {
                bodyLines.Add(line);
            }
        }

        return (ts, vb, string.Join("\n", bodyLines).Trim(), new AutonomousReportMeta(explicitAuto, reqInspect, inspectionReason));
    }

    private static string BuildSystemSummary(string sysRaw)
    {
        if (string.IsNullOrWhiteSpace(sysRaw)) return "";

        var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in sysRaw.Replace("\r\n", "\n").Split('\n'))
        {
            int idx = line.IndexOf(':');
            if (idx <= 0) continue;
            string k = line[..idx].Trim();
            string v = line[(idx + 1)..].Trim();
            if (!string.IsNullOrEmpty(k) && !string.IsNullOrEmpty(v))
            {
                kv[k] = v;
            }
        }

        var parts = new List<string>();
        if (kv.TryGetValue("Renderer", out string? ren) && kv.TryGetValue("Presenter", out string? pres))
        {
            parts.Add($"{ren}/{pres}");
        }
        if (kv.TryGetValue("Frame rate setting", out string? fps))
        {
            parts.Add($"{fps} FPS");
        }
        if (kv.TryGetValue("Widescreen", out string? wide))
        {
            parts.Add($"Widescreen {wide}");
        }
        if (kv.TryGetValue("Native scale", out string? scale))
        {
            parts.Add($"Scale {scale}");
        }
        return parts.Count > 0 ? string.Join(" · ", parts) : "";
    }

    private static (List<(string Label, string Value)> SystemEntries, List<(string Label, string Value)> CaptureEntries)
        BuildStructuredEntries(string sysRaw, string ts, string vb)
    {
        var sys = new List<(string Label, string Value)>();
        var cap = new List<(string Label, string Value)>();
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(sysRaw))
        {
            foreach (string line in sysRaw.Replace("\r\n", "\n").Split('\n'))
            {
                int idx = line.IndexOf(':');
                if (idx <= 0) continue;
                string k = line[..idx].Trim();
                string v = line[(idx + 1)..].Trim();
                if (string.IsNullOrEmpty(k) || string.IsNullOrEmpty(v)) continue;
                fields.TryAdd(k, v);
            }
        }

        string? GetField(params string[] keys)
        {
            foreach (string key in keys)
            {
                if (fields.TryGetValue(key, out string? val) && !string.IsNullOrWhiteSpace(val))
                {
                    return val.Trim();
                }
            }
            return null;
        }

        // Concise user-facing SYSTEM card (full diagnostics remain in system.txt + Copy LLM Prompt)
        if (GetField("Device Alias", "Device") is { } deviceVal)
        {
            sys.Add(("Device", deviceVal));
        }

        string? osBase = GetField("OS Description", "Linux Distro");
        string? verId = GetField("Linux Version ID");
        string? osVal = !string.IsNullOrEmpty(osBase)
            ? (!string.IsNullOrEmpty(verId) && !osBase.Contains(verId, StringComparison.OrdinalIgnoreCase)
                ? $"{osBase} {verId}"
                : osBase)
            : GetField("OS", "Host OS");
        if (!string.IsNullOrEmpty(osVal))
        {
            sys.Add(("OS", osVal));
        }

        if (GetField("CPU") is { } cpuVal)
        {
            sys.Add(("CPU", cpuVal));
        }
        else if (GetField("CPU Cores") is { } coresVal)
        {
            sys.Add(("CPU", int.TryParse(coresVal, out _) ? $"{coresVal} cores" : coresVal));
        }

        if (GetField("GPU") is { } gpuVal)
        {
            sys.Add(("GPU", gpuVal));
        }
        if (GetField("RAM", "System RAM") is { } ramVal)
        {
            sys.Add(("RAM", ramVal));
        }
        if (GetField("Golem Version", "Golem Play Version") is { } playVerVal)
        {
            sys.Add(("Golem", char.IsDigit(playVerVal[0]) ? $"v{playVerVal}" : playVerVal));
        }

        // Concise CAPTURE DETAILS card
        if (!string.IsNullOrWhiteSpace(ts)) cap.Add(("Captured", ts));
        if (GetField("RC Version", "Port Version", "Version") is { } verVal) cap.Add(("Version", verVal));
        if (GetField("Launch Mode") is { } modeVal) cap.Add(("Mode", modeVal));
        if (GetField("Exit Code") is { } exitVal) cap.Add(("Exit Code", exitVal));

        string? vblankVal = !string.IsNullOrWhiteSpace(vb) ? vb.Trim() : GetField("VBlank");
        if (!string.IsNullOrEmpty(vblankVal)) cap.Add(("VBlank", vblankVal));

        if (GetField("Renderer") is { } rendererVal) cap.Add(("Renderer", rendererVal));
        if (GetField("Presenter") is { } presenterVal) cap.Add(("Presenter", presenterVal));
        if (GetField("Frame Rate Setting") is { } fpsVal) cap.Add(("Frame Rate", $"{fpsVal} FPS"));
        if (GetField("Widescreen") is { } widescreenVal) cap.Add(("Widescreen", widescreenVal));
        if (GetField("Native Scale") is { } nativeScaleVal) cap.Add(("Native Scale", nativeScaleVal));

        return (sys, cap);
    }

    private static string MakePreview(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "(No player note)";
        string single = string.Join(" ", text.Replace('\r', ' ').Replace('\n', ' ')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return single.Length <= 150 ? single : single[..147] + "...";
    }

    private static int StatusPriority(string status) => NormalizeStatus(status) switch
    {
        "pinned" => 0,
        "open" => 1,
        "archived" => 2,
        _ => 1
    };

    private static Dictionary<string, string> LoadStatusMap(string indexPath)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(indexPath)) return map;
        try
        {
            JsonNode? node = JsonNode.Parse(File.ReadAllText(indexPath));
            if (node is JsonObject obj)
            {
                foreach (var kv in obj)
                {
                    if (kv.Value is JsonValue jv && jv.TryGetValue(out string? s))
                    {
                        map[kv.Key] = NormalizeStatus(s);
                    }
                }
            }
        }
        catch
        {
        }
        return map;
    }

    private static void SaveStatusMap(string indexPath, IReadOnlyDictionary<string, string> map)
    {
        try
        {
            var obj = new JsonObject();
            foreach (var kv in map.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                obj[kv.Key] = kv.Value;
            }
            string tmp = indexPath + ".tmp";
            File.WriteAllText(tmp, obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
            File.Move(tmp, indexPath, overwrite: true);
        }
        catch
        {
        }
    }

    private static string SafeReadText(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : ""; }
        catch { return ""; }
    }

    public static void RunSelfTest()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"golem_bugrep_test_{Guid.NewGuid():N}");
        try
        {
            string reportsDir = Path.Combine(tempRoot, "userdata", "reports");
            Directory.CreateDirectory(reportsDir);
            string zipPath = Path.Combine(reportsDir, "bug_report_000123_20261130-010203.zip");

            using (ZipArchive zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                AddTextEntry(zip, "note.txt", "Timestamp: 2026-11-30 01:02:03\nVBlank: 123\n\n--- Player Note ---\nAudio stutters in intro\n");
                AddTextEntry(zip, "system.txt", "Game: test-pc\nOS: Windows 11\nSystem RAM: 16 GB\nRenderer: pc\nPresenter: vulkan\nFrame rate setting: 30\nWidescreen: on\n");
                AddTextEntry(zip, "state.json", "{\"vblank\": 123}\n");
                ZipArchiveEntry jpgEntry = zip.CreateEntry("screenshot.jpg");
                using (Stream js = jpgEntry.Open())
                {
                    js.Write(new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
                }
            }

            List<PortBugReportItem> first = ScanAndUnpackReports(tempRoot, "Test Game");
            string? shotPath = first[0].ScreenshotPath;
            if (first.Count != 1
                || !Regex.IsMatch(first[0].Id, @"^golem_br-test_game-\d{5}$")
                || first[0].Status != "open"
                || first[0].VBlank != "123"
                || first[0].CaptureEntries.Count == 0
                || first[0].SystemEntries.Count == 0
                || first[0].ZipSizeBytes <= 0
                || shotPath is null
                || !shotPath.EndsWith("screenshot.jpg", StringComparison.OrdinalIgnoreCase)
                || !first[0].PlayerNote.Contains("Audio stutters", StringComparison.Ordinal)
                || !first[0].SystemSummary.Contains("pc/vulkan", StringComparison.Ordinal)
                || !File.Exists(Path.Combine(first[0].UnpackedDir, "note.txt")))
            {
                throw new InvalidOperationException("PortBugReportService initial scan/unpack failed.");
            }

            SetStatus(tempRoot, first[0].Id, "pinned");
            List<PortBugReportItem> second = ScanAndUnpackReports(tempRoot);
            if (second.Count != 1 || second[0].Status != "pinned")
            {
                throw new InvalidOperationException("PortBugReportService SetStatus persistence failed.");
            }

            string prompt = BuildPromptForReport("TestGame", "ps2", tempRoot, null, first[0]);
            if (!prompt.Contains(first[0].UnpackedDir, StringComparison.Ordinal)
                || !prompt.Contains("Audio stutters", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("PortBugReportService BuildPromptForReport failed.");
            }

            string unpackedParent = Path.GetDirectoryName(first[0].UnpackedDir) ?? reportsDir;
            string secondId = "golem_br-test_game-99999";
            string secondUnpacked = Path.Combine(unpackedParent, secondId);
            Directory.CreateDirectory(secondUnpacked);
            File.WriteAllText(Path.Combine(first[0].UnpackedDir, "settings.json"), "{\"v\":1}\n");
            File.WriteAllText(Path.Combine(secondUnpacked, "settings.json"), "{\"v\":1}\n");
            File.WriteAllText(Path.Combine(secondUnpacked, "system.txt"), "Game: test-pc\nOS: Windows 11\nSystem RAM: 16 GB\nRenderer: pc\nPresenter: vulkan\nFrame rate setting: 30\nWidescreen: on\n");
            first[0].Files.Add("settings.json");

            var secondMock = new PortBugReportItem
            {
                Id = secondId,
                GameTitle = "Test Game",
                Platform = "ps2",
                PcPortDir = tempRoot,
                UnpackedDir = secondUnpacked,
                Timestamp = "2026-11-30 01:05:00",
                VBlank = "456",
                PlayerNote = "Menu flickers when switching tabs",
                Files = ["note.txt", "settings.json", "system.txt", "screenshot.jpg"]
            };
            string bundled = BuildPromptForSelectedReports([first[0], secondMock]);
            if (!bundled.Contains("Reports Root", StringComparison.Ordinal)
                || !bundled.Contains("Shared Context", StringComparison.Ordinal)
                || !bundled.Contains(first[0].Id, StringComparison.Ordinal)
                || !bundled.Contains(secondMock.Id, StringComparison.Ordinal)
                || !bundled.Contains("Audio stutters", StringComparison.Ordinal)
                || !bundled.Contains("Menu flickers", StringComparison.Ordinal)
                || !bundled.Contains($"{secondId}/screenshot.jpg", StringComparison.Ordinal)
                || bundled.Contains($"{secondId}/note.txt", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("PortBugReportService BuildPromptForSelectedReports failed.");
            }

            if (!ArchiveReport(first[0]))
            {
                throw new InvalidOperationException("PortBugReportService ArchiveReport returned false.");
            }
            string expectedArchZip = Path.Combine(reportsDir, ArchivedDirName, first[0].Id + ".zip");
            string expectedArchUnpacked = Path.Combine(reportsDir, ArchivedDirName, "unpacked", first[0].Id);
            if (File.Exists(zipPath)
                || Directory.Exists(Path.Combine(reportsDir, "unpacked", first[0].Id))
                || !File.Exists(expectedArchZip)
                || !Directory.Exists(expectedArchUnpacked)
                || first[0].Status != "archived"
                || !string.Equals(first[0].UnpackedDir, expectedArchUnpacked, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("PortBugReportService ArchiveReport did not move files cleanly into archived/.");
            }
            string archivedPrompt = BuildPromptForReport("TestGame", "ps2", tempRoot, null, first[0]);
            if (!archivedPrompt.Contains(expectedArchUnpacked, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("PortBugReportService BuildPromptForReport did not reflect archived UnpackedDir.");
            }
            List<PortBugReportItem> afterArchiveScan = ScanAndUnpackReports(tempRoot);
            PortBugReportItem? reloadedArchived = afterArchiveScan.FirstOrDefault(r => string.Equals(r.Id, first[0].Id, StringComparison.OrdinalIgnoreCase));
            if (afterArchiveScan.Count != 2 || reloadedArchived is null || reloadedArchived.Status != "archived")
            {
                throw new InvalidOperationException("PortBugReportService ScanAndUnpackReports did not reload archived report.");
            }
            var mockProjList = new List<ResolvedProjectRecord> { new() { PcPortDir = tempRoot } };
            (long archBytes, int archCount) = GetArchiveStats(mockProjList);
            if (archCount != 1 || archBytes <= 0)
            {
                throw new InvalidOperationException($"PortBugReportService GetArchiveStats failed (count={archCount}, bytes={archBytes}).");
            }
            if (!UnarchiveReport(first[0])
                || Directory.Exists(Path.Combine(reportsDir, ArchivedDirName))
                || !File.Exists(Path.Combine(reportsDir, first[0].Id + ".zip")))
            {
                throw new InvalidOperationException("PortBugReportService UnarchiveReport did not restore files from archived/.");
            }
            if (!ArchiveReport(first[0]))
            {
                throw new InvalidOperationException("PortBugReportService re-archive failed.");
            }
            (int clearedCnt, long freedBytes, int clearFailed) = ClearAllArchives(mockProjList);
            if (clearFailed != 0 || clearedCnt != 1 || freedBytes <= 0 || Directory.Exists(Path.Combine(reportsDir, ArchivedDirName)))
            {
                throw new InvalidOperationException($"PortBugReportService ClearAllArchives failed (cleared={clearedCnt}, freed={freedBytes}, fail={clearFailed}).");
            }
            (long zeroBytes, int zeroCount) = GetArchiveStats(mockProjList);
            if (zeroBytes != 0 || zeroCount != 0)
            {
                throw new InvalidOperationException("PortBugReportService archive stats not zero after ClearAllArchives.");
            }
            File.SetAttributes(Path.Combine(secondUnpacked, "settings.json"), FileAttributes.ReadOnly);
            if (!DeleteReport(secondMock))
            {
                throw new InvalidOperationException("PortBugReportService DeleteReport returned false.");
            }
            if (Directory.Exists(unpackedParent)) ForceDeleteDirectory(unpackedParent);
            if (File.Exists(Path.Combine(reportsDir, IndexFileName))) ForceDeleteFile(Path.Combine(reportsDir, IndexFileName));
            if (Directory.EnumerateFileSystemEntries(reportsDir).Any())
            {
                throw new InvalidOperationException("PortBugReportService left unexpected files after archive/clear self-test.");
            }

            // 1) Legacy autonomous smoke bundle -> auto-purged
            string legacySmokeZip = Path.Combine(reportsDir, "golem_br-test_game-11111.zip");
            using (ZipArchive zip = ZipFile.Open(legacySmokeZip, ZipArchiveMode.Create))
            {
                AddTextEntry(zip, "note.txt", "Autonomous smoke verification bundle\n");
                AddTextEntry(zip, "state.json", "{\"frames\": 100}\n");
            }
            List<PortBugReportItem> legacyScan = ScanAndUnpackReports(tempRoot, "Test Game");
            if (legacyScan.Count != 0 || File.Exists(legacySmokeZip) || Directory.Exists(Path.Combine(reportsDir, "unpacked")))
            {
                throw new InvalidOperationException("PortBugReportService failed to auto-purge legacy autonomous smoke report.");
            }

            // 2) Explicit autonomous report without user inspection -> auto-purged
            string autoTransientZip = Path.Combine(reportsDir, "golem_br-test_game-22222.zip");
            using (ZipArchive zip = ZipFile.Open(autoTransientZip, ZipArchiveMode.Create))
            {
                AddTextEntry(zip, "note.txt", "Checked camera yaw after hook change\n");
                AddTextEntry(zip, "state.json", "{\"origin\":\"autonomous\",\"requires_user_inspection\":false}\n");
            }
            List<PortBugReportItem> transientScan = ScanAndUnpackReports(tempRoot, "Test Game");
            if (transientScan.Count != 0 || File.Exists(autoTransientZip) || Directory.Exists(Path.Combine(reportsDir, "unpacked")))
            {
                throw new InvalidOperationException("PortBugReportService failed to auto-purge transient autonomous report.");
            }

            // 3) Autonomous report claiming inspection=true but missing reason -> auto-purged
            string autoMissingReasonZip = Path.Combine(reportsDir, "golem_br-test_game-33333.zip");
            using (ZipArchive zip = ZipFile.Open(autoMissingReasonZip, ZipArchiveMode.Create))
            {
                AddTextEntry(zip, "note.txt", "Missing reason test\n");
                AddTextEntry(zip, "state.json", "{\"origin\":\"llm\",\"requires_user_inspection\":true,\"inspection_reason\":\"   \"}\n");
            }
            List<PortBugReportItem> missingReasonScan = ScanAndUnpackReports(tempRoot, "Test Game");
            if (missingReasonScan.Count != 0 || File.Exists(autoMissingReasonZip) || Directory.Exists(Path.Combine(reportsDir, "unpacked")))
            {
                throw new InvalidOperationException("PortBugReportService failed to auto-purge autonomous report lacking inspection_reason.");
            }

            // 4) Autonomous report with requires_user_inspection=true + inspection_reason -> retained & surfaced
            const string expectedReason = "Verify Mission 1 skybox seam after widescreen patch";
            string autoInspectZip = Path.Combine(reportsDir, "golem_br-test_game-44444.zip");
            using (ZipArchive zip = ZipFile.Open(autoInspectZip, ZipArchiveMode.Create))
            {
                AddTextEntry(zip, "note.txt", "Timestamp: 2026-12-06 19:30:00\n\n--- Player Note ---\nCaptured right after spawning into Mission 1\n");
                AddTextEntry(zip, "state.json", $"{{\"origin\":\"autonomous\",\"requires_user_inspection\":true,\"inspection_reason\":\"{expectedReason}\"}}\n");
            }
            List<PortBugReportItem> inspectScan = ScanAndUnpackReports(tempRoot, "Test Game");
            if (inspectScan.Count != 1
                || !inspectScan[0].IsAutonomous
                || inspectScan[0].Origin != "autonomous"
                || !inspectScan[0].RequiresUserInspection
                || inspectScan[0].InspectionReason != expectedReason)
            {
                throw new InvalidOperationException("PortBugReportService failed to retain autonomous report requiring user inspection.");
            }
            string autoPrompt = BuildPromptForReport("Test Game", "n64", tempRoot, null, inspectScan[0]);
            if (!autoPrompt.Contains("Why Inspection Is Needed", StringComparison.Ordinal)
                || !autoPrompt.Contains(expectedReason, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("PortBugReportService prompt missing autonomous inspection reason.");
            }
            if (!DeleteReport(inspectScan[0]) || Directory.EnumerateFileSystemEntries(reportsDir).Any())
            {
                throw new InvalidOperationException("PortBugReportService failed to clean up autonomous inspection self-test report.");
            }

            // 5) Verbose launch crash report prompt + ArchiveReport rebasing
            string verboseCrashZip = Path.Combine(reportsDir, "golem_br-test_game-crash-55555.zip");
            using (ZipArchive zip = ZipFile.Open(verboseCrashZip, ZipArchiveMode.Create))
            {
                AddTextEntry(zip, "note.txt", "[AUTO LAUNCH FAILURE REPORT] Test Game (v1.0.10) failed on win-x64 (Proton) (ExitCode=1).\n");
                AddTextEntry(zip, "system.txt",
                    "Game: Test Game\nGameId: test-game\nPlatform: n64\nRC Version: v1.0.10\nDevice Alias: Legion Go S\n" +
                    "Host OS: Unix 7.2.15.1\nLaunch Mode: win-x64 (Proton)\nExit Code: -9\nCaptured UTC: 2026-12-13T06:51:44Z\n" +
                    "Golem Play Version: 0.1.52\nOS Description: SteamOS\nArchitecture: X64 / Process=X64\n" +
                    "Linux Distro: SteamOS\nLinux Version ID: 3.9.8\nKernel: Linux version 7.2.15-valve1\n");
                AddTextEntry(zip, "launch_diagnostics.txt", "[Attempt: Primary]\nRunner: /home/deck/.steam/steam/steamapps/common/SteamLinuxRuntime_sniper/_v2-entry-point\nResult: ExitCode=1 | Elapsed=1.50s\n");
                AddTextEntry(zip, "port.log", "ERROR: ld.so: object 'gameoverlayrenderer.so' ignored.\n[ProtonRecovery:C] Trying DirectPython\nfatal: wine init failed\n");
                AddTextEntry(zip, "crash_logs/steam-0.log", "Proton: Upgrading prefix\nwine: failed to initialize\n");
                AddTextEntry(zip, "state.json", "{\"origin\":\"player\",\"launch_failed\":true}\n");
            }
            List<PortBugReportItem> verboseScan = ScanAndUnpackReports(tempRoot, "Test Game");
            if (verboseScan.Count != 1)
            {
                throw new InvalidOperationException("PortBugReportService failed to unpack verbose crash report.");
            }
            PortBugReportItem vr = verboseScan[0];
            var noisyLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "Game", "GameId", "Platform", "Host OS", "Captured UTC", "Architecture", "Linux Distro", "Linux Version ID", "Kernel"
            };
            if (vr.SystemEntries.Count > 5
                || !vr.SystemEntries.Any(e => e.Label == "Device" && e.Value == "Legion Go S")
                || !vr.SystemEntries.Any(e => e.Label == "OS" && e.Value == "SteamOS 3.9.8")
                || !vr.SystemEntries.Any(e => e.Label == "Golem" && e.Value == "v0.1.52")
                || vr.SystemEntries.Any(e => noisyLabels.Contains(e.Label))
                || !vr.CaptureEntries.Any(e => e.Label == "Captured")
                || !vr.CaptureEntries.Any(e => e.Label == "Version" && e.Value == "v1.0.10")
                || !vr.CaptureEntries.Any(e => e.Label == "Mode" && e.Value == "win-x64 (Proton)")
                || !vr.CaptureEntries.Any(e => e.Label == "Exit Code" && e.Value == "-9")
                || !vr.SystemRaw.Contains("Architecture: X64", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("PortBugReportService did not declutter SystemEntries/CaptureEntries while preserving SystemRaw.");
            }
            if (!ArchiveReport(verboseScan[0]) || !verboseScan[0].UnpackedDir.Contains(ArchivedDirName, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("ArchiveReport must rebase item.UnpackedDir into archived/unpacked.");
            }
            string verbosePrompt = BuildPromptForReport("Test Game", "n64", tempRoot, null, verboseScan[0]);
            if (!verbosePrompt.Contains("## System & Environment (system.txt)", StringComparison.Ordinal)
                || !verbosePrompt.Contains("Architecture: X64 / Process=X64", StringComparison.Ordinal)
                || !verbosePrompt.Contains("## Launch Diagnostics (launch_diagnostics.txt)", StringComparison.Ordinal)
                || !verbosePrompt.Contains("## Log & Crash Excerpts", StringComparison.Ordinal)
                || !verbosePrompt.Contains("fatal: wine init failed", StringComparison.Ordinal)
                || !verbosePrompt.Contains("wine: failed to initialize", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("BuildPromptForReport did not include full inline diagnostics and crash excerpts.");
            }
            if (!DeleteReport(verboseScan[0]) || Directory.EnumerateFileSystemEntries(reportsDir).Any())
            {
                throw new InvalidOperationException("PortBugReportService failed to clean up verbose crash self-test report.");
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
            }
            catch
            {
            }
        }
    }

    private static void AddTextEntry(ZipArchive zip, string name, string content)
    {
        ZipArchiveEntry entry = zip.CreateEntry(name);
        using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
        writer.Write(content);
    }
}
