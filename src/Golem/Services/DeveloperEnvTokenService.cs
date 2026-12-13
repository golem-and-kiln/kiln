using System.Diagnostics;
using System.Text;

namespace Golem.Play.Services;

/// <summary>
/// Manages the optional SteamGridDB API key through OS environment variables (<c>GOLEM_STEAMGRIDDB_KEY</c>)
/// so keys are never written into Golem configuration files, JSON, or logs.
/// </summary>
public static class DeveloperEnvTokenService
{
    public const string SteamGridDbEnvVarName = "GOLEM_STEAMGRIDDB_KEY";

    private static readonly string[] SgdbEnvOrder = [SteamGridDbEnvVarName, "STEAMGRIDDB_API_KEY"];

    public static (string? Key, string SourceLabel, bool IsManagedVar) GetSteamGridDbKeyInfo()
        => ReadManagedOrFallbackEnvVar(SteamGridDbEnvVarName, SgdbEnvOrder);

    public static Task<(bool Ok, string Message)> SaveSteamGridDbKeyToOsEnvAsync(string? rawKey, CancellationToken ct = default)
        => SaveOsEnvVarAsync(SteamGridDbEnvVarName, rawKey, "SteamGridDB API key", ct);

    public static Task<(bool Ok, string Message)> ClearSteamGridDbKeyFromOsEnvAsync(CancellationToken ct = default)
        => ClearOsEnvVarAsync(SteamGridDbEnvVarName, ct);

    private static (string? Value, string SourceLabel, bool IsManagedVar) ReadManagedOrFallbackEnvVar(
        string primaryVar,
        IReadOnlyList<string> searchOrder)
    {
        foreach (string name in searchOrder)
        {
            string? val = Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Process);
            if (!string.IsNullOrWhiteSpace(val))
            {
                string trimmed = val.Trim();
                bool managed = string.Equals(name, primaryVar, StringComparison.Ordinal);
                string label = managed
                    ? (OperatingSystem.IsWindows() ? $"OS User Env ({primaryVar})" : $"OS Session Env ({primaryVar})")
                    : $"Inherited Env ({name})";
                return (trimmed, label, managed);
            }
        }

        if (OperatingSystem.IsWindows())
        {
            foreach (string name in searchOrder)
            {
                string? val = Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User);
                if (!string.IsNullOrWhiteSpace(val))
                {
                    string trimmed = val.Trim();
                    Environment.SetEnvironmentVariable(name, trimmed, EnvironmentVariableTarget.Process);
                    bool managed = string.Equals(name, primaryVar, StringComparison.Ordinal);
                    return (trimmed, $"Windows User Env ({name})", managed);
                }
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            foreach (string name in searchOrder)
            {
                string? systemdVal = TryReadSystemdUserEnvVar(name);
                if (!string.IsNullOrWhiteSpace(systemdVal))
                {
                    string trimmed = systemdVal.Trim();
                    Environment.SetEnvironmentVariable(name, trimmed, EnvironmentVariableTarget.Process);
                    bool managed = string.Equals(name, primaryVar, StringComparison.Ordinal);
                    return (trimmed, $"Systemd User Env ({name})", managed);
                }
            }

            string? envFileVal = TryReadLinuxEnvFileVar(primaryVar);
            if (!string.IsNullOrWhiteSpace(envFileVal))
            {
                string trimmed = envFileVal.Trim();
                Environment.SetEnvironmentVariable(primaryVar, trimmed, EnvironmentVariableTarget.Process);
                return (trimmed, $"Linux environment.d ({primaryVar})", true);
            }
        }

        return (null, "Not set", false);
    }

    private static async Task<(bool Ok, string Message)> SaveOsEnvVarAsync(
        string varName,
        string? rawValue,
        string friendlyName,
        CancellationToken ct)
    {
        string value = (rawValue ?? "").Trim();
        if (string.IsNullOrEmpty(value))
        {
            return (false, $"Paste a valid {friendlyName} first.");
        }
        if (value.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch)))
        {
            return (false, "Key cannot contain spaces, newlines, or control characters.");
        }

        Environment.SetEnvironmentVariable(varName, value, EnvironmentVariableTarget.Process);

        if (OperatingSystem.IsWindows())
        {
            try
            {
                await Task.Run(
                    () => Environment.SetEnvironmentVariable(varName, value, EnvironmentVariableTarget.User),
                    ct).ConfigureAwait(false);
                return (true, $"Saved to Windows User env ({varName}); zero plain/local storage in Golem.");
            }
            catch (Exception ex)
            {
                return (false, $"Failed to write Windows User env variable: {ex.Message}");
            }
        }

        if (OperatingSystem.IsLinux())
        {
            bool systemdOk = await TryRunSystemctlUserAsync(["set-environment", $"{varName}={value}"], ct).ConfigureAwait(false);
            string confPath = GetLinuxEnvDropInPath(varName);
            try
            {
                string? dir = Path.GetDirectoryName(confPath);
                if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                await File.WriteAllTextAsync(confPath, $"{varName}={value}\n", new UTF8Encoding(false), ct).ConfigureAwait(false);
                File.SetUnixFileMode(confPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                return (
                    true,
                    systemdOk
                        ? $"Handed off to systemd user env & ~/.config/environment.d ({varName}, mode 0600)."
                        : $"Written to ~/.config/environment.d ({varName}, mode 0600) & active session.");
            }
            catch (Exception ex)
            {
                return systemdOk
                    ? (true, $"Handed off to systemd user env ({varName}); drop-in write note: {ex.Message}")
                    : (false, $"Failed to persist OS environment variable: {ex.Message}");
            }
        }

        return (true, $"Set {varName} in active OS process environment.");
    }

    private static async Task<(bool Ok, string Message)> ClearOsEnvVarAsync(string varName, CancellationToken ct)
    {
        Environment.SetEnvironmentVariable(varName, null, EnvironmentVariableTarget.Process);

        if (OperatingSystem.IsWindows())
        {
            try
            {
                await Task.Run(
                    () => Environment.SetEnvironmentVariable(varName, null, EnvironmentVariableTarget.User),
                    ct).ConfigureAwait(false);
                return (true, $"Removed {varName} from Windows User & active process environment.");
            }
            catch (Exception ex)
            {
                return (false, $"Failed to clear Windows User env variable: {ex.Message}");
            }
        }

        if (OperatingSystem.IsLinux())
        {
            await TryRunSystemctlUserAsync(["unset-environment", varName], ct).ConfigureAwait(false);
            string confPath = GetLinuxEnvDropInPath(varName);
            try
            {
                if (File.Exists(confPath)) File.Delete(confPath);
                return (true, $"Removed {varName} from systemd user env & environment.d.");
            }
            catch (Exception ex)
            {
                return (false, $"Removed systemd env, but failed deleting environment.d file: {ex.Message}");
            }
        }

        return (true, $"Cleared {varName} from active environment.");
    }

    private static string GetLinuxEnvDropInPath(string varName)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".config", "environment.d", "91-golem-steamgriddb.conf");
    }

    private static string? TryReadLinuxEnvFileVar(string varName)
    {
        try
        {
            string path = GetLinuxEnvDropInPath(varName);
            if (!File.Exists(path)) return null;
            string prefix = $"{varName}=";
            foreach (string rawLine in File.ReadAllLines(path))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                if (line.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return line[prefix.Length..].Trim().Trim('"');
                }
            }
        }
        catch
        {
        }
        return null;
    }

    private static string? TryReadSystemdUserEnvVar(string varName)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "systemctl",
                ArgumentList = { "--user", "show-environment" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (proc is null) return null;
            string output = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(1500) || proc.ExitCode != 0) return null;

            string prefix = $"{varName}=";
            foreach (string line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return line[prefix.Length..].TrimEnd('\r').Trim();
                }
            }
        }
        catch
        {
        }
        return null;
    }

    private static async Task<bool> TryRunSystemctlUserAsync(IEnumerable<string> args, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "systemctl",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("--user");
            foreach (string a in args) psi.ArgumentList.Add(a);

            using var proc = Process.Start(psi);
            if (proc is null) return false;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
