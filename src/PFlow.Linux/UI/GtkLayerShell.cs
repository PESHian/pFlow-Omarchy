using System.Runtime.InteropServices;

namespace PFlow.Linux.UI;

/// Minimal P/Invoke wrapper for libgtk4-layer-shell.so.0 so Hyprland/wlroots overlay surfaces
/// float bottom-center with keyboard_mode = NONE and never steal keyboard focus.
public static class GtkLayerShell
{
    public const int LayerOverlay = 3;
    // Hyprland hides the top layer under a fullscreen client. Overlay stays above it.
    internal static void SetCardLayer(nint window, bool recovery) =>
        gtk_layer_set_layer(window, recovery ? 2 : LayerOverlay);

    public const int EdgeLeft = 0;
    public const int EdgeRight = 1;
    public const int EdgeTop = 2;
    public const int EdgeBottom = 3;

    public const int KeyboardModeNone = 0;

    const int RtldNow = 0x0002;
    const int RtldGlobal = 0x0100;

    static int preloaded;

    /// Must be called before GTK initializes Wayland so libgtk4-layer-shell interposes libwayland-client.
    public static bool PreloadBeforeGtkInit()
    {
        if (Interlocked.Exchange(ref preloaded, 1) == 1) return true;
        try {
            return dlopen("libgtk4-layer-shell.so.0", RtldNow | RtldGlobal) != 0;
        } catch {
            return false;
        }
    }

    public static bool IsSupported()
    {
        try {
            return gtk_layer_is_supported();
        } catch {
            return false;
        }
    }

    public static bool ConfigureOverlay(nint gtkWindowHandle, string layerNamespace, int bottomMargin, int keyboardMode = KeyboardModeNone)
    {
        if (gtkWindowHandle == 0 || !IsSupported()) return false;
        try {
            gtk_layer_init_for_window(gtkWindowHandle);
            gtk_layer_set_namespace(gtkWindowHandle, layerNamespace);
            gtk_layer_set_layer(gtkWindowHandle, LayerOverlay);
            gtk_layer_set_keyboard_mode(gtkWindowHandle, keyboardMode);
            gtk_layer_set_exclusive_zone(gtkWindowHandle, -1);
            gtk_layer_set_anchor(gtkWindowHandle, EdgeBottom, true);
            gtk_layer_set_anchor(gtkWindowHandle, EdgeTop, false);
            gtk_layer_set_anchor(gtkWindowHandle, EdgeLeft, false);
            gtk_layer_set_anchor(gtkWindowHandle, EdgeRight, false);
            gtk_layer_set_margin(gtkWindowHandle, EdgeBottom, bottomMargin);
            return true;
        } catch {
            return false;
        }
    }

    internal static void PositionCapsule(nint window, int x, int y)
    {
        bool custom = x >= 0 && y >= 0;
        gtk_layer_set_anchor(window, EdgeLeft, custom);
        gtk_layer_set_anchor(window, EdgeTop, custom);
        gtk_layer_set_anchor(window, EdgeBottom, !custom);
        gtk_layer_set_margin(window, EdgeBottom, custom ? 0 : WaylandCapsuleWindow.BottomMarginPx);
        gtk_layer_set_margin(window, EdgeLeft, custom ? x : 0);
        gtk_layer_set_margin(window, EdgeTop, custom ? y : 0);
    }

    public static void SetBottomMargin(nint gtkWindowHandle, int bottomMargin)
    {
        if (gtkWindowHandle == 0) return;
        try { gtk_layer_set_margin(gtkWindowHandle, EdgeBottom, bottomMargin); } catch { }
    }

    [DllImport("libc", EntryPoint = "dlopen")]
    static extern nint dlopen([MarshalAs(UnmanagedType.LPUTF8Str)] string filename, int flags);

    const string LayerShellLib = "libgtk4-layer-shell.so.0";
    [DllImport(LayerShellLib)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool gtk_layer_is_supported();
    [DllImport(LayerShellLib)] static extern void gtk_layer_init_for_window(nint window);
    [DllImport(LayerShellLib)] static extern void gtk_layer_set_namespace(nint window, [MarshalAs(UnmanagedType.LPUTF8Str)] string nameSpace);
    [DllImport(LayerShellLib)] static extern void gtk_layer_set_layer(nint window, int layer);
    [DllImport(LayerShellLib)] static extern void gtk_layer_set_keyboard_mode(nint window, int mode);
    [DllImport(LayerShellLib)] static extern void gtk_layer_set_exclusive_zone(nint window, int zone);
    [DllImport(LayerShellLib)] static extern void gtk_layer_set_anchor(nint window, int edge, [MarshalAs(UnmanagedType.Bool)] bool anchorToEdge);
    [DllImport(LayerShellLib)] static extern void gtk_layer_set_margin(nint window, int edge, int marginSize);
}
