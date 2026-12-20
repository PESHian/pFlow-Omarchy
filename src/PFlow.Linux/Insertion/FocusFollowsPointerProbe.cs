using System.Diagnostics;
using System.Text.Json;
using PFlow.Linux.Platform;

namespace PFlow.Linux.Insertion;

/// Queries the desktop's own focus-follows-pointer setting (Hyprland input:follow_mouse == 1;
/// GNOME org.gnome.desktop.wm.preferences focus-mode in sloppy/mouse).
public static class FocusFollowsPointerProbe
{
    public const int DefaultMotionThresholdPx = 16;

    public static bool IsEnabled(LinuxSessionKind session) => session switch {
        LinuxSessionKind.HyprlandWlroots => ParseHyprlandFollowMouse(Run("hyprctl", ["-j", "getoption", "input:follow_mouse"])),
        LinuxSessionKind.GnomeWayland => ParseGnomeFocusMode(Run("gsettings", ["get", "org.gnome.desktop.wm.preferences", "focus-mode"])),
        _ => false,
    };

    public static bool ParseHyprlandFollowMouse(string? json) => ParseHyprOption(json) == 1;

    public static bool ParseGnomeFocusMode(string? raw)
    {
        string v = (raw ?? "").Trim().Trim('\'', '"');
        return v.Equals("sloppy", StringComparison.OrdinalIgnoreCase) || v.Equals("mouse", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsTouchpadTapToClickEnabled(LinuxSessionKind session) => session switch {
        LinuxSessionKind.HyprlandWlroots => ParseHyprlandTapToClick(Run("hyprctl", ["-j", "getoption", "input:touchpad:tap-to-click"])),
        LinuxSessionKind.GnomeWayland => ParseGnomeTapToClick(Run("gsettings", ["get", "org.gnome.desktop.peripherals.touchpad", "tap-to-click"])),
        _ => true,
    };

    public static bool ParseHyprlandTapToClick(string? json) => (ParseHyprOption(json) ?? 1) != 0;

    public static bool ParseGnomeTapToClick(string? raw) =>
        !(raw ?? "").Trim().Trim('\'', '"').Equals("false", StringComparison.OrdinalIgnoreCase);

    static int? ParseHyprOption(string? json)
    {
        try {
            if (!string.IsNullOrWhiteSpace(json)) {
                using var doc = JsonDocument.Parse(json);
                var r = doc.RootElement;
                if (r.TryGetProperty("bool", out var b) && b.ValueKind is JsonValueKind.True or JsonValueKind.False) return b.ValueKind == JsonValueKind.True ? 1 : 0;
                if (r.TryGetProperty("int", out var el) && el.TryGetInt32(out int v)) return v;
            }
        } catch { }
        return null;
    }

    static string? Run(string exe, string[] args)
    {
        try {
            var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (string a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p == null) return null;
            var rd = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(350)) { try { p.Kill(); } catch { } return null; }
            return p.ExitCode == 0 && rd.Wait(150) ? rd.Result : null;
        } catch { return null; }
    }
}
