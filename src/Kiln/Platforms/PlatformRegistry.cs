namespace DecompObserver.Platforms;

public static class PlatformRegistry
{
    private static readonly string[] HubMarkers =
    [
        "PC Games",
        "PlayStation 2",
        "PlayStation 1",
        "Nintendo 64",
        "Nintedo 64"
    ];

    public static string ResolveHubRoot(string? explicitRoot = null)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(explicitRoot))
        {
            candidates.Add(Path.GetFullPath(explicitRoot));
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(AppContext.BaseDirectory))
            {
                candidates.Add(AppContext.BaseDirectory);
            }
            candidates.Add(Directory.GetCurrentDirectory());
        }

        foreach (string start in candidates)
        {
            try
            {
                var dir = new DirectoryInfo(start);
                for (int depth = 0; depth < 8 && dir is not null; depth++, dir = dir.Parent)
                {
                    if (IsDecompHubRoot(dir.FullName))
                    {
                        return dir.FullName;
                    }
                }
            }
            catch { }
        }

        if (!string.IsNullOrWhiteSpace(explicitRoot))
        {
            return Path.GetFullPath(explicitRoot);
        }

        string exeDir = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        return !string.IsNullOrEmpty(exeDir) && Directory.Exists(exeDir)
            ? exeDir
            : Directory.GetCurrentDirectory();
    }

    public static bool IsDecompHubRoot(string path)
        => HubMarkers.Any(marker => Directory.Exists(Path.Combine(path, marker)));

    public static IReadOnlyList<IPlatformProvider> CreateDefaultProviders() =>
        new IPlatformProvider[]
        {
            new N64PlatformProvider(),
            new PcPlatformProvider(),
            new Ps1PlatformProvider(),
            new Ps2PlatformProvider(),
            new PspPlatformProvider(),
            new PsVitaPlatformProvider(),
            new SaturnPlatformProvider(),
            new WiiUPlatformProvider()
        }
        .OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
        .ToArray();
}
