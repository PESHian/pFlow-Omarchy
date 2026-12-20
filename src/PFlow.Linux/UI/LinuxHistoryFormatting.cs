using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using PFlow.Core;
using PFlow.Linux.Input;
using PFlow.Linux.Insertion;
using PFlow.Linux.Platform;

namespace PFlow.Linux.UI;

/// Pure-C# formatting and persistence helpers for History, Usage, Templates,
/// Troubleshooting log export, and XDG autostart.
public static class LinuxHistoryFormatting
{
    public const string Inserted = "Inserted";
    public const string CheckTheField = "Check the field";
    public const string Kept = "Kept";

    const string LegacyUnconfirmedPrefix = "The input method did not confirm delivery.";
    const string WindowsUnconfirmedPrefix = "Insertion could not be confirmed";
    const string WindowsUncheckedPrefix = "Inserted without checking";
    const string WindowsPastedPrefix = "Pasted";

    public static string When(DateTimeOffset created, DateTimeOffset now)
    {
        var local = created.ToLocalTime();
        var today = now.ToLocalTime().Date;
        string time = local.ToString("t", CultureInfo.CurrentCulture);
        if (local.Date == today) return "Today " + time;
        if (local.Date == today.AddDays(-1)) return "Yesterday " + time;
        return local.ToString(local.Year == today.Year ? "MMM d" : "MMM d, yyyy", CultureInfo.CurrentCulture) + " " + time;
    }

    public static string Words(string text, int limit = 72)
    {
        string one = Regex.Replace(text ?? "", @"\s+", " ").Trim();
        if (one.Length <= limit) return one;
        int cut = one.LastIndexOf(' ', limit);
        return one[..(cut >= limit / 2 ? cut : limit)] + "…";
    }

    public static string Status(string status) =>
        status.StartsWith("Inserted", StringComparison.Ordinal) &&
        !status.StartsWith(WindowsUncheckedPrefix, StringComparison.Ordinal) ? Inserted
        : status == CheckTheField ||
          status.StartsWith(LegacyUnconfirmedPrefix, StringComparison.Ordinal) ||
          status.StartsWith(WindowsUnconfirmedPrefix, StringComparison.Ordinal) ||
          status.StartsWith(WindowsUncheckedPrefix, StringComparison.Ordinal) ||
          status.StartsWith(WindowsPastedPrefix, StringComparison.Ordinal) ? CheckTheField
        : Kept;

    public static IReadOnlyList<Transcript> Filter(IEnumerable<Transcript> items, string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return items.ToList();
        string needle = query.Trim();
        return items.Where(t => t.Text.Contains(needle, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public static string EmptyHistoryMessage(string? query) =>
        string.IsNullOrWhiteSpace(query) ? "No dictations yet. Your takes appear here." : "No matches";

    public static string UsageTime(Usage usage)
    {
        if (usage.Seconds <= 0) return "—";
        long seconds = (long)usage.Seconds;
        return seconds < 60
            ? $"{seconds}s"
            : seconds < 3600
                ? $"{seconds / 60}m {seconds % 60}s"
                : $"{seconds / 3600}h {seconds % 3600 / 60}m";
    }

    public static string Pace(Usage usage) => usage.Seconds > 0 ? usage.WordsPerMinute.ToString("N0") : "—";

    public static string TimingNote(Usage total) =>
        total.Seconds <= 0
            ? "Speaking pace will appear when dictations have recorded timing. Earlier word totals have no reliable timing."
            : total.TimedWords < total.Words
                ? $"Speaking pace uses {total.TimedWords:N0} words with recorded timing. Earlier word totals have no reliable timing."
                : "Speaking pace uses recorded dictation time, including pauses.";
}

public static class LinuxTroubleshootingExport
{
    public static string Title => SettingsCopy.Shared.Switches.Log.Title;
    public static string NoteLine => SettingsCopy.Shared.Switches.Log.Line;
    public static string SaveTitle => SettingsCopy.Shared.Troubleshooting.SaveTitle;
    public static string SaveDetail => SettingsCopy.Shared.Troubleshooting.SaveDetail;
    public static string ButtonLabel => SettingsCopy.Shared.Troubleshooting.SaveButton;

    public static string Note(bool on) => on
        ? "pFlow notes each step it takes, never your words. Turning it off deletes the log."
        : "Off. If pFlow misbehaves, turn it on: it notes each step it takes, never your words.";

    public static IReadOnlyList<DiagField> BuildHeader(
        LinuxPaths paths,
        LinuxSessionKind session,
        Preferences prefs,
        string? keyHelperMode) => [
            new("pFlow", paths.Identity.Version),
            new("OS", RuntimeInformation.OSDescription),
            new("Arch", RuntimeInformation.ProcessArchitecture.ToString()),
            new("Session", session.ToString()),
            new("Listener", SpeechListeners.Resolve(prefs.SpeechListener)),
            new("Language", prefs.Language),
            new("LiveText", LiveTextModes.Resolve(prefs.LiveTextMode)),
            new("ActivationKey", LinuxActivationKeys.Resolve(prefs.ActivationKey).Id),
            new("KeyHelper", keyHelperMode ?? "unknown"),
        ];

    public const string Failed = "pFlow couldn’t save the log.";

    public static (bool Ok, string Message) WriteToPath(
        string? path,
        TroubleshootingLog log,
        IReadOnlyList<DiagField> header)
    {
        try {
            if (string.IsNullOrWhiteSpace(path)) return (false, Failed);
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, log.Report(header), new UTF8Encoding(false));
            return (true, "Saved: " + Path.GetFileName(path));
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return (false, Failed);
        }
    }
}

public static class LinuxAutostart
{
    public static string EntryPath(LinuxPaths paths, Func<string, string?>? getEnv = null)
    {
        var env = getEnv ?? Environment.GetEnvironmentVariable;
        string? xdgConfig = env("XDG_CONFIG_HOME");
        string configHome = !string.IsNullOrWhiteSpace(xdgConfig) && xdgConfig[0] == '/'
            ? Path.GetFullPath(xdgConfig)
            : Path.Combine(paths.HomeDirectory, ".config");
        return Path.Combine(configHome, "autostart", paths.Identity.AppId + ".desktop");
    }

    static bool HasLoginEntry(LinuxPaths paths, Func<string, string?>? getEnv)
    {
        string? dirs = (getEnv ?? Environment.GetEnvironmentVariable)("XDG_CONFIG_DIRS");
        if (string.IsNullOrEmpty(dirs)) dirs = "/etc/xdg";
        return dirs.Split(':').Any(dir => Path.IsPathRooted(dir) &&
            File.Exists(Path.Combine(dir, "autostart", paths.Identity.AppId + ".desktop")));
    }

    public static bool IsEnabled(LinuxPaths paths, Func<string, string?>? getEnv = null)
    {
        string path = EntryPath(paths, getEnv);
        if (!File.Exists(path)) return HasLoginEntry(paths, getEnv);
        try {
            return !File.ReadLines(path).Any(line => line.Trim() is "Hidden=true" or "X-GNOME-Autostart-enabled=false");
        } catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static void SetEnabled(LinuxPaths paths, bool enabled, string? execPath = null, Func<string, string?>? getEnv = null)
    {
        string path = EntryPath(paths, getEnv);
        // A same-name user entry with Hidden=true masks the package default, including after upgrades.
        bool packaged = HasLoginEntry(paths, getEnv);
        if (enabled == packaged) {
            File.Delete(path);
            return;
        }
        string dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        if (!enabled) {
            File.WriteAllText(path, "[Desktop Entry]\nType=Application\nName=pFlow\nHidden=true\n", new UTF8Encoding(false));
            return;
        }
        string exe = !string.IsNullOrWhiteSpace(execPath) ? execPath : (Environment.ProcessPath ?? "/usr/bin/pflow");
        string content = $"""
            [Desktop Entry]
            Type=Application
            Name=pFlow
            Comment=Push-to-talk local dictation
            Exec="{exe}" --background
            Icon={paths.Identity.AppId}
            Terminal=false
            Categories=Utility;Audio;
            X-GNOME-Autostart-enabled=true
            """;
        File.WriteAllText(path, content + "\n", new UTF8Encoding(false));
    }
}
