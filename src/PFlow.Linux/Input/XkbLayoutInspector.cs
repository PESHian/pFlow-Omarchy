using System.Diagnostics;

namespace PFlow.Linux.Input;

/// Detects whether the active XKB keyboard layout maps Right Alt to AltGr (ISO_Level3_Shift).
public static class XkbLayoutInspector
{
    static readonly HashSet<string> AltGrVariants = new(StringComparer.OrdinalIgnoreCase) {
        "intl", "altgr-intl", "alt-intl", "euro", "nodeadkeys", "deadgraveacute",
    };

    static readonly HashSet<string> LayoutsWithoutAltGr = new(StringComparer.OrdinalIgnoreCase) {
        "us", "jp", "kr", "cn",
    };

    public static bool HasAltGr(Func<string, string?>? getEnv = null)
    {
        var env = getEnv ?? Environment.GetEnvironmentVariable;
        string? layout = env("XKB_DEFAULT_LAYOUT");
        string? variant = env("XKB_DEFAULT_VARIANT");
        string? options = env("XKB_DEFAULT_OPTIONS");
        if (!string.IsNullOrWhiteSpace(layout) || !string.IsNullOrWhiteSpace(options)) {
            return HasAltGrFromSpec(layout, variant, options);
        }

        if (TryQuerySetXkbMap(out string? qLayout, out string? qVariant, out string? qOptions)) {
            return HasAltGrFromSpec(qLayout, qVariant, qOptions);
        }

        return false;
    }

    public static bool HasAltGrFromSpec(string? layout, string? variant, string? options)
    {
        if (!string.IsNullOrWhiteSpace(options)) {
            foreach (string opt in options.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                if (opt.Equals("lv3:ralt_switch", StringComparison.OrdinalIgnoreCase) ||
                    opt.Equals("lv3:ralt_switch_multikey", StringComparison.OrdinalIgnoreCase)) {
                    return true;
                }
            }
        }

        string primaryLayout = FirstCsv(layout);
        string primaryVariant = FirstCsv(variant);
        if (string.IsNullOrEmpty(primaryLayout)) return false;
        if (AltGrVariants.Contains(primaryVariant)) return true;
        return !LayoutsWithoutAltGr.Contains(primaryLayout);
    }

    static string FirstCsv(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        int comma = value.IndexOf(',');
        return (comma >= 0 ? value[..comma] : value).Trim();
    }

    static bool TryQuerySetXkbMap(out string? layout, out string? variant, out string? options)
    {
        layout = variant = options = null;
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY"))) return false;
        try {
            using var proc = Process.Start(new ProcessStartInfo("setxkbmap", "-query") {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            if (proc == null || !proc.WaitForExit(300) || proc.ExitCode != 0) return false;
            foreach (string line in proc.StandardOutput.ReadToEnd().Split('\n')) {
                int idx = line.IndexOf(':');
                if (idx <= 0) continue;
                string key = line[..idx].Trim();
                string val = line[(idx + 1)..].Trim();
                if (key.Equals("layout", StringComparison.OrdinalIgnoreCase)) layout = val;
                else if (key.Equals("variant", StringComparison.OrdinalIgnoreCase)) variant = val;
                else if (key.Equals("options", StringComparison.OrdinalIgnoreCase)) options = val;
            }
            return layout != null || options != null;
        } catch {
            return false;
        }
    }
}
