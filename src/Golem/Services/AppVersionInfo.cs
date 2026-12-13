using System.Reflection;
using System.Text.Json;
using Golem.Sync;

namespace Golem.Play.Services;

public static class AppVersionInfo
{
    public static LocalBuildInfo LoadCurrent()
    {
        try
        {
            string infoPath = Path.Combine(AppContext.BaseDirectory, "build_info.json");
            if (File.Exists(infoPath))
            {
                LocalBuildInfo? parsed = JsonSerializer.Deserialize<LocalBuildInfo>(
                    File.ReadAllText(infoPath),
                    GolemSyncDefaults.JsonOptions);
                if (parsed is not null && !string.IsNullOrWhiteSpace(parsed.BuildId))
                {
                    if (string.IsNullOrWhiteSpace(parsed.Version))
                    {
                        parsed.Version = ReadAssemblyMetadata("GolemPlayVersion") ?? "0.1.22";
                    }
                    return parsed;
                }
            }
        }
        catch
        {
        }

        string? metaVer = ReadAssemblyMetadata("GolemPlayVersion");
        string? metaBuild = ReadAssemblyMetadata("GolemPlayBuildId");
        string? infoVer = typeof(AppVersionInfo).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            int plusIdx = infoVer.IndexOf('+');
            if (plusIdx > 0) infoVer = infoVer[..plusIdx];
        }

        return new LocalBuildInfo
        {
            Version = !string.IsNullOrWhiteSpace(metaVer) ? metaVer : (!string.IsNullOrWhiteSpace(infoVer) ? infoVer : "0.1.22"),
            BuildId = !string.IsNullOrWhiteSpace(metaBuild) ? metaBuild : "dev",
            BuildUtc = "",
            Tag = "golem-play-v0.1.0-beta"
        };
    }

    public static string FormatDisplay(string? version)
    {
        string raw = (version ?? "").Trim();
        if (raw.StartsWith('v') || raw.StartsWith('V'))
        {
            raw = raw[1..].Trim();
        }
        int dash = raw.IndexOf('-');
        if (dash > 0)
        {
            raw = raw[..dash].Trim();
        }
        return string.IsNullOrWhiteSpace(raw) ? "v0.1.22" : $"v{raw}";
    }

    public static bool IsDevBinDirectory()
    {
        string baseDir = Path.GetFullPath(AppContext.BaseDirectory).Replace('\\', '/');
        return baseDir.Contains("/bin/Debug/", StringComparison.OrdinalIgnoreCase)
            || baseDir.Contains("/bin/Release/", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ReadAssemblyMetadata(string key)
    {
        return typeof(AppVersionInfo).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => string.Equals(a.Key, key, StringComparison.OrdinalIgnoreCase))
            ?.Value;
    }
}
