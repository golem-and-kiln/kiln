using System.Diagnostics;
using System.Text;
using Avalonia.Platform;

namespace Golem.Play.Services;

public static class LinuxDesktopIntegrationService
{
    public static (bool Success, string DesktopFilePath, string Message) EnsureRegistered(bool createDesktopShortcut = false)
    {
        if (!OperatingSystem.IsLinux())
        {
            return (false, "", "Linux app registration is only needed on Linux / SteamOS.");
        }

        try
        {
            string appDir = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string exePath = File.Exists(Path.Combine(appDir, "Golem"))
                ? Path.Combine(appDir, "Golem")
                : Path.Combine(appDir, "Golem.Play");
            string launchScriptPath = File.Exists(Path.Combine(appDir, "launch_golem.sh"))
                ? Path.Combine(appDir, "launch_golem.sh")
                : Path.Combine(appDir, "launch_golem_play.sh");
            string installScriptPath = File.Exists(Path.Combine(appDir, "install_golem.sh"))
                ? Path.Combine(appDir, "install_golem.sh")
                : Path.Combine(appDir, "install_golem_play.sh");

            TryChmod755(exePath);
            TryChmod755(launchScriptPath);
            TryChmod755(installScriptPath);

            string execTarget = File.Exists(launchScriptPath) ? launchScriptPath : exePath;
            if (!File.Exists(execTarget))
            {
                return (false, "", $"Could not locate Golem executable in '{appDir}'.");
            }

            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home))
            {
                home = Environment.GetEnvironmentVariable("HOME") ?? "/tmp";
            }

            string iconDir = Path.Combine(home, ".local", "share", "icons", "hicolor", "256x256", "apps");
            string iconPath = Path.Combine(iconDir, "golem.png");
            Directory.CreateDirectory(iconDir);

            string bundledIcon = File.Exists(Path.Combine(appDir, "golem.png"))
                ? Path.Combine(appDir, "golem.png")
                : Path.Combine(appDir, "golem-play.png");
            if (File.Exists(bundledIcon))
            {
                File.Copy(bundledIcon, iconPath, overwrite: true);
            }
            else
            {
                try
                {
                    using Stream? iconStream = AssetLoader.Open(new Uri("avares://Golem/Assets/golem-icon.png"));
                    if (iconStream is not null)
                    {
                        using var ms = new MemoryStream();
                        iconStream.CopyTo(ms);
                        byte[] bytes = ms.ToArray();
                        if (bytes.Length > 0)
                        {
                            File.WriteAllBytes(iconPath, bytes);
                            try
                            {
                                if (!File.Exists(bundledIcon))
                                {
                                    File.WriteAllBytes(bundledIcon, bytes);
                                }
                            }
                            catch
                            {
                            }
                        }
                    }
                }
                catch
                {
                }
            }

            string iconValue = File.Exists(iconPath) ? iconPath : "applications-games";
            string desktopContent = string.Join('\n', new[]
            {
                "[Desktop Entry]",
                "Version=1.0",
                "Type=Application",
                "Name=Golem",
                "GenericName=Golem Handheld Launcher",
                "Comment=Play and sync Kiln PC ports over LAN",
                $"Exec=\"{execTarget}\"",
                $"Path={appDir}",
                $"Icon={iconValue}",
                "Terminal=false",
                "Categories=Game;Utility;",
                "StartupNotify=true",
                "StartupWMClass=Golem",
                ""
            });

            string appsDir = Path.Combine(home, ".local", "share", "applications");
            Directory.CreateDirectory(appsDir);
            string appDesktopPath = Path.Combine(appsDir, "golem.desktop");
            File.WriteAllText(appDesktopPath, desktopContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            TryChmod755(appDesktopPath);

            if (createDesktopShortcut)
            {
                string desktopDir = Path.Combine(home, "Desktop");
                if (Directory.Exists(desktopDir))
                {
                    string shortcutPath = Path.Combine(desktopDir, "Golem.desktop");
                    File.WriteAllText(shortcutPath, desktopContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                    TryChmod755(shortcutPath);
                }
            }

            TryRunBestEffort("update-desktop-database", appsDir);
            TryRunBestEffort("gtk-update-icon-cache", Path.Combine(home, ".local", "share", "icons", "hicolor"));

            return (true, appDesktopPath, "Registered Golem app shortcut for Steam Non-Steam Games & KDE Menu.");
        }
        catch (Exception ex)
        {
            return (false, "", $"Linux app registration failed: {ex.Message}");
        }
    }

    private static void TryChmod755(string path)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists(path)) return;
        try
        {
            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        catch
        {
        }
    }

    private static void TryRunBestEffort(string fileName, string arg)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add(arg);
            using var proc = Process.Start(psi);
            proc?.WaitForExit(2000);
        }
        catch
        {
        }
    }
}
