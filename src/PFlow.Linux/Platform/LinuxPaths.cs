using System.Runtime.InteropServices;

namespace PFlow.Linux.Platform;

public sealed record LinuxAppIdentity(string AppId, string FolderName, string Version)
{
    public static readonly LinuxAppIdentity Release = new("dev.pesh.pflow", "pflow", "2026.2.0");
    public static readonly LinuxAppIdentity Dev = new("dev.pesh.pflow.dev", "pflow-dev", "2026.2.0-dev");

    public static LinuxAppIdentity Current(bool dev = false) => dev ? Dev : Release;
}

public sealed class LinuxPaths
{
    public LinuxAppIdentity Identity { get; }
    public string HomeDirectory { get; }
    public string ConfigDirectory { get; }
    public string UserDataDirectory { get; }
    public string StateDirectory { get; }
    public string LogsDirectory { get; }
    public string AppBaseDirectory { get; }

    public LinuxPaths(
        LinuxAppIdentity? identity = null,
        Func<string, string?>? getEnv = null,
        string? appBaseDirectory = null)
    {
        Identity = identity ?? LinuxAppIdentity.Release;
        var env = getEnv ?? Environment.GetEnvironmentVariable;
        HomeDirectory = CleanAbsolute(env("HOME")) ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(HomeDirectory))
            throw new InvalidOperationException("HOME is not set.");

        string configHome = CleanAbsolute(env("XDG_CONFIG_HOME")) ?? Path.Combine(HomeDirectory, ".config");
        string dataHome = CleanAbsolute(env("XDG_DATA_HOME")) ?? Path.Combine(HomeDirectory, ".local", "share");
        string stateHome = CleanAbsolute(env("XDG_STATE_HOME")) ?? Path.Combine(HomeDirectory, ".local", "state");

        ConfigDirectory = Path.Combine(configHome, Identity.FolderName);
        UserDataDirectory = Path.Combine(dataHome, Identity.FolderName);
        StateDirectory = Path.Combine(stateHome, Identity.FolderName);
        LogsDirectory = Path.Combine(StateDirectory, "Logs");
        AppBaseDirectory = CleanAbsolute(appBaseDirectory) ?? AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
    }

    public string ResolveDownloadsDirectory(Func<string, string?>? getEnv = null)
    {
        var env = getEnv ?? Environment.GetEnvironmentVariable;
        string configHome = CleanAbsolute(env("XDG_CONFIG_HOME")) ?? Path.Combine(HomeDirectory, ".config");
        string userDirs = Path.Combine(configHome, "user-dirs.dirs");
        if (File.Exists(userDirs)) {
            foreach (string rawLine in File.ReadLines(userDirs)) {
                string line = rawLine.Trim();
                if (!line.StartsWith("XDG_DOWNLOAD_DIR=", StringComparison.Ordinal)) continue;
                string value = line["XDG_DOWNLOAD_DIR=".Length..].Trim();
                if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') value = value[1..^1];
                value = value.Replace("$HOME", HomeDirectory, StringComparison.Ordinal);
                if (IsSafeAbsolutePath(value)) return Path.GetFullPath(value);
            }
        }
        return Path.Combine(HomeDirectory, "Downloads");
    }

    public string ResolveModelsDirectory()
    {
        string[] candidates = [
            Path.Combine(AppBaseDirectory, "models"),
            "/usr/lib/pflow/models",
            Path.Combine(UserDataDirectory, "models"),
        ];
        foreach (string candidate in candidates) {
            if (Directory.Exists(candidate)) return candidate;
        }
        return candidates[0];
    }

    public string ResolveEnginesDirectory()
    {
        string[] candidates = [AppBaseDirectory, "/usr/lib/pflow", UserDataDirectory];
        foreach (string candidate in candidates) {
            if (File.Exists(Path.Combine(candidate, "pflow-whisper")) ||
                File.Exists(Path.Combine(candidate, "parakeet-engine", "pflow-parakeet"))) {
                return candidate;
            }
        }
        return candidates[0];
    }

    public void EnsurePrivateDirectories()
    {
        EnsurePrivateDirectory(ConfigDirectory);
        EnsurePrivateDirectory(UserDataDirectory);
        EnsurePrivateDirectory(StateDirectory);
    }

    /// Enforces umask(0077) so StateStore.Write atomic saves and logs are created mode 0600.
    public static uint ApplyPrivateUmask() => umask(0x3Fu);

    public static void EnsurePrivateDirectory(string path)
    {
        Directory.CreateDirectory(path);
        if (OperatingSystem.IsLinux()) {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    static string? CleanAbsolute(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string trimmed = value.Trim();
        return IsSafeAbsolutePath(trimmed) ? Path.GetFullPath(trimmed) : null;
    }

    static bool IsSafeAbsolutePath(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value[0] != '/' || value.Contains('\0')) return false;
        foreach (string segment in value.Split('/', StringSplitOptions.RemoveEmptyEntries)) {
            if (segment == "..") return false;
        }
        return true;
    }

    [DllImport("libc", EntryPoint = "umask", SetLastError = false)]
    static extern uint umask(uint mask);
}
