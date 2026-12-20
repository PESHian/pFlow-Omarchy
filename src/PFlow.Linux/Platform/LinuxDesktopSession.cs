using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace PFlow.Linux.Platform;

public enum LinuxSessionKind
{
    Unknown,
    HyprlandWlroots,
    GnomeWayland,
    X11,
}

public sealed record ActiveWindowInfo(
    string Program,
    string WindowClass,
    string FocusedClass,
    int Pid,
    long WindowId = 0);

public interface IActiveWindowProvider
{
    ActiveWindowInfo? GetActiveWindow();
}

public static class LinuxDesktopSession
{
    public static LinuxSessionKind Detect(Func<string, string?>? getEnv = null)
    {
        var env = getEnv ?? Environment.GetEnvironmentVariable;
        string sessionType = (env("XDG_SESSION_TYPE") ?? "").Trim();
        string wayland = (env("WAYLAND_DISPLAY") ?? "").Trim();
        string display = (env("DISPLAY") ?? "").Trim();
        string desktop = (env("XDG_CURRENT_DESKTOP") ?? "").Trim();
        string hyprSig = (env("HYPRLAND_INSTANCE_SIGNATURE") ?? "").Trim();

        bool isWayland = !string.IsNullOrEmpty(wayland) || sessionType.Equals("wayland", StringComparison.OrdinalIgnoreCase);
        if (isWayland) {
            if (desktop.Contains("GNOME", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(hyprSig)) {
                return LinuxSessionKind.GnomeWayland;
            }
            if (!string.IsNullOrEmpty(hyprSig) ||
                desktop.Contains("Hyprland", StringComparison.OrdinalIgnoreCase) ||
                desktop.Contains("sway", StringComparison.OrdinalIgnoreCase) ||
                desktop.Contains("wlroots", StringComparison.OrdinalIgnoreCase) ||
                desktop.Contains("river", StringComparison.OrdinalIgnoreCase) ||
                desktop.Contains("wayfire", StringComparison.OrdinalIgnoreCase)) {
                return LinuxSessionKind.HyprlandWlroots;
            }
            return LinuxSessionKind.Unknown;
        }

        if (!string.IsNullOrEmpty(display) || sessionType.Equals("x11", StringComparison.OrdinalIgnoreCase)) {
            return LinuxSessionKind.X11;
        }

        return LinuxSessionKind.Unknown;
    }

    /// Reads the focused window's class and process name without reading or logging its title.
    public static ActiveWindowInfo? QueryActiveWindow(LinuxSessionKind session) => session switch {
        LinuxSessionKind.HyprlandWlroots => QueryHyprlandActiveWindow(),
        LinuxSessionKind.X11 => QueryX11ActiveWindow(),
        _ => null,
    };

    internal static ActiveWindowInfo? ParseHyprlandActiveWindowJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            string winClass = doc.RootElement.TryGetProperty("class", out var c) && c.ValueKind == JsonValueKind.String
                ? c.GetString() ?? "" : "";
            string initialClass = doc.RootElement.TryGetProperty("initialClass", out var ic) && ic.ValueKind == JsonValueKind.String
                ? ic.GetString() ?? "" : "";
            int pid = doc.RootElement.TryGetProperty("pid", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int v)
                ? v : 0;
            long windowId = 0;
            if (doc.RootElement.TryGetProperty("address", out var addrEl) && addrEl.ValueKind == JsonValueKind.String) {
                windowId = ParseHexWindowId(addrEl.GetString());
            }
            if (string.IsNullOrEmpty(winClass) && string.IsNullOrEmpty(initialClass) && pid <= 0 && windowId <= 0) return null;
            string prog = ReadProcessComm(pid) ?? (string.IsNullOrEmpty(winClass) ? initialClass : winClass);
            return new ActiveWindowInfo(prog, winClass, initialClass, pid, windowId);
        } catch {
            return null;
        }
    }

    static ActiveWindowInfo? QueryHyprlandActiveWindow()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HYPRLAND_INSTANCE_SIGNATURE"))) return null;
        try {
            using var proc = Process.Start(new ProcessStartInfo("hyprctl", "activewindow -j") {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            if (proc == null) return null;
            if (!proc.WaitForExit(300)) {
                try { proc.Kill(); } catch { }
                return null;
            }
            if (proc.ExitCode != 0) return null;
            return ParseHyprlandActiveWindowJson(proc.StandardOutput.ReadToEnd());
        } catch {
            return null;
        }
    }

    static ActiveWindowInfo? QueryX11ActiveWindow()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY"))) return null;
        nint dpy = XOpenDisplay(null);
        if (dpy == 0) return null;
        try {
            nint root = XDefaultRootWindow(dpy);
            nint activeAtom = XInternAtom(dpy, "_NET_ACTIVE_WINDOW", false);
            nint pidAtom = XInternAtom(dpy, "_NET_WM_PID", false);
            nint classAtom = XInternAtom(dpy, "WM_CLASS", false);

            nint activeWin = ReadX11WindowProperty(dpy, root, activeAtom);
            if (activeWin == 0) return null;

            int pid = (int)ReadX11CardinalProperty(dpy, activeWin, pidAtom);
            var (instance, cls) = ReadX11WmClass(dpy, activeWin, classAtom);
            string prog = ReadProcessComm(pid) ?? (string.IsNullOrEmpty(instance) ? cls : instance);
            return new ActiveWindowInfo(prog, cls, instance, pid, (long)activeWin);
        } catch {
            return null;
        } finally {
            XCloseDisplay(dpy);
        }
    }

    internal static long ParseHexWindowId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        ReadOnlySpan<char> span = raw.AsSpan().Trim();
        if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) span = span[2..];
        if (!ulong.TryParse(span, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out ulong parsed))
            return 0;
        long id = unchecked((long)(parsed & 0x7FFF_FFFF_FFFF_FFFFUL));
        return id > 0 ? id : 0;
    }

    static string? ReadProcessComm(int pid)
    {
        if (pid <= 0) return null;
        try {
            string path = $"/proc/{pid}/comm";
            if (!File.Exists(path)) return null;
            string comm = File.ReadAllText(path).Trim();
            return string.IsNullOrEmpty(comm) ? null : comm;
        } catch {
            return null;
        }
    }

    static nint ReadX11WindowProperty(nint dpy, nint win, nint atom)
    {
        if (XGetWindowProperty(dpy, win, atom, 0, 1, false, 0, out _, out int fmt, out nint nitems, out _, out nint prop) != 0 || prop == 0)
            return 0;
        try {
            if (nitems < 1 || fmt != 32) return 0;
            return Marshal.ReadIntPtr(prop);
        } finally {
            XFree(prop);
        }
    }

    static long ReadX11CardinalProperty(nint dpy, nint win, nint atom)
    {
        if (XGetWindowProperty(dpy, win, atom, 0, 1, false, 0, out _, out int fmt, out nint nitems, out _, out nint prop) != 0 || prop == 0)
            return 0;
        try {
            if (nitems < 1 || fmt != 32) return 0;
            return Marshal.ReadIntPtr(prop).ToInt64();
        } finally {
            XFree(prop);
        }
    }

    static (string Instance, string Class) ReadX11WmClass(nint dpy, nint win, nint atom)
    {
        if (XGetWindowProperty(dpy, win, atom, 0, 256, false, 0, out _, out int fmt, out nint nitems, out _, out nint prop) != 0 || prop == 0)
            return ("", "");
        try {
            if (fmt != 8 || nitems <= 0) return ("", "");
            int len = (int)Math.Min(nitems.ToInt64(), 1024);
            byte[] bytes = new byte[len];
            Marshal.Copy(prop, bytes, 0, len);
            string[] parts = Encoding.UTF8.GetString(bytes).Split('\0', StringSplitOptions.RemoveEmptyEntries);
            string inst = parts.Length > 0 ? parts[0] : "";
            string cls = parts.Length > 1 ? parts[1] : inst;
            return (inst, cls);
        } finally {
            XFree(prop);
        }
    }

    [DllImport("libX11.so.6")] static extern nint XOpenDisplay([MarshalAs(UnmanagedType.LPUTF8Str)] string? name);
    [DllImport("libX11.so.6")] static extern int XCloseDisplay(nint display);
    [DllImport("libX11.so.6")] static extern nint XDefaultRootWindow(nint display);
    [DllImport("libX11.so.6")] static extern nint XInternAtom(nint display, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, bool onlyIfExists);
    [DllImport("libX11.so.6")] static extern int XGetWindowProperty(
        nint display, nint window, nint property, nint longOffset, nint longLength, bool delete, nint reqType,
        out nint actualType, out int actualFormat, out nint nitems, out nint bytesAfter, out nint prop);
    [DllImport("libX11.so.6")] static extern int XFree(nint data);
}
