using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace PFlow.Linux.UI;

/// Shared non-focusing X11 override-redirect overlay window used for Live Preview and Copy Card
/// on X11 and GNOME Wayland (via XWayland) where gtk4-layer-shell is unavailable.
/// - Never takes keyboard focus (override_redirect + InputHint=False + TOOLTIP window type).
/// - Centers on the primary RandR monitor so multi-monitor setups never straddle two screens.
/// - Handles Expose events and sets backing store so frames are never blank or lost when covered.
internal sealed class X11OverrideOverlayWindow : IDisposable
{
    const nuint CWBackingStore = 1u << 6;
    const nuint CWOverrideRedirect = 1u << 9;
    const nuint CWSaveUnder = 1u << 10;
    const nuint CWEventMask = 1u << 11;
    const int AlwaysBackingStore = 2;
    const nint ButtonPressMask = 1 << 2;
    const nint ExposureMask = 1 << 15;
    const int PropModeReplace = 0;
    const int ButtonPressEvent = 4;
    const int ExposeEvent = 12;
    const int PangoWrapWordChar = 2;
    const int PangoEllipsizeStart = 1;
    const int PangoEllipsizeEnd = 3;
    const int PangoScale = 1024;
    const nint InputHintFlag = 1;

    readonly int width;
    readonly int height;
    readonly int bottomMargin;
    readonly bool acceptClicks;
    readonly Action<nint> drawCallback;
    readonly Action<int, int>? clickCallback;
    readonly ConcurrentQueue<Action> actions = new();
    readonly object stateSync = new();

    Thread? pumpThread;
    nint display;
    nuint window;
    nint surface;
    string windowTitle;
    volatile bool mapped;
    volatile bool stopping;
    bool initAttempted;
    bool disposed;

    public bool IsVisible => mapped;

    public X11OverrideOverlayWindow(
        string initialTitle,
        int width,
        int height,
        int bottomMargin,
        bool acceptClicks,
        Action<nint> drawCallback,
        Action<int, int>? clickCallback = null)
    {
        windowTitle = initialTitle;
        this.width = width;
        this.height = height;
        this.bottomMargin = bottomMargin;
        this.acceptClicks = acceptClicks;
        this.drawCallback = drawCallback;
        this.clickCallback = clickCallback;
    }

    public void SetTitle(string title)
    {
        lock (stateSync) windowTitle = title;
        Enqueue(() => {
            if (display != 0 && window != 0) {
                try {
                    XStoreName(display, window, title);
                    XFlush(display);
                } catch { }
            }
        });
    }

    public bool Reveal()
    {
        if (disposed) return false;
        if (!EnsureStarted()) return false;
        Enqueue(() => {
            if (display == 0 || window == 0) return;
            try {
                if (!mapped) {
                    XMapRaised(display, window);
                    mapped = true;
                }
                RedrawOnThread();
            } catch { }
        });
        return true;
    }

    public void RequestRedraw()
    {
        if (disposed || !mapped) return;
        Enqueue(RedrawOnThread);
    }

    public void Conceal()
    {
        if (disposed) return;
        if (pumpThread == null) {
            mapped = false;
            return;
        }
        Enqueue(() => {
            if (display == 0 || window == 0 || !mapped) return;
            try {
                XUnmapWindow(display, window);
                XFlush(display);
            } catch { }
            mapped = false;
        });
    }

    bool EnsureStarted()
    {
        lock (stateSync) {
            if (pumpThread != null) return true;
            if (initAttempted) return false;
            initAttempted = true;

            using var ready = new ManualResetEventSlim(false);
            string title = windowTitle;
            bool ok = false;
            var thread = new Thread(() => RunPump(title, ready, v => ok = v)) {
                IsBackground = true,
                Name = "pflow-x11-overlay",
            };
            thread.Start();
            ready.Wait(TimeSpan.FromSeconds(2));
            if (ok) {
                pumpThread = thread;
                return true;
            }
            return false;
        }
    }

    void Enqueue(Action action)
    {
        if (disposed || stopping) return;
        actions.Enqueue(action);
    }

    void RunPump(string initialTitle, ManualResetEventSlim ready, Action<bool> setOk)
    {
        try {
            if (!CreateWindowOnThread(initialTitle)) {
                setOk(false);
                ready.Set();
                return;
            }
            setOk(true);
            ready.Set();

            while (!stopping) {
                while (actions.TryDequeue(out var act)) {
                    try { act(); } catch { }
                }
                if (stopping) break;

                bool needsRedraw = false;
                while (display != 0 && XPending(display) > 0) {
                    XNextEvent(display, out var ev);
                    if (ev.type == ExposeEvent && ev.exposeCount == 0 && mapped) {
                        needsRedraw = true;
                    } else if (ev.type == ButtonPressEvent && mapped && acceptClicks && clickCallback != null) {
                        int bx = ev.buttonX;
                        int by = ev.buttonY;
                        try { clickCallback(bx, by); } catch { }
                    }
                }
                if (needsRedraw && mapped) {
                    RedrawOnThread();
                }

                if (actions.IsEmpty && !stopping) {
                    Thread.Sleep(16);
                }
            }
        } catch {
            if (!ready.IsSet) {
                setOk(false);
                ready.Set();
            }
        } finally {
            CleanupOnThread();
        }
    }

    bool CreateWindowOnThread(string initialTitle)
    {
        display = XOpenDisplay(null);
        if (display == 0) return false;

        int screen = XDefaultScreen(display);
        nuint root = XDefaultRootWindow(display);
        var (monX, monY, monW, monH) = ResolvePrimaryMonitor(display, root, screen);
        int x = monX + Math.Max(0, (monW - width) / 2);
        int y = monY + Math.Max(0, monH - height - bottomMargin);

        window = XCreateSimpleWindow(display, root, x, y, (uint)width, (uint)height, 0, 0x22303C, 0x0B1014);
        if (window == 0) return false;

        var attrs = new XSetWindowAttributes {
            override_redirect = 1,
            backing_store = AlwaysBackingStore,
            save_under = 1,
            event_mask = ExposureMask | (acceptClicks ? ButtonPressMask : 0),
        };
        XChangeWindowAttributes(
            display,
            window,
            CWOverrideRedirect | CWBackingStore | CWSaveUnder | CWEventMask,
            ref attrs);

        XStoreName(display, window, initialTitle);

        nint hintsPtr = XAllocWMHints();
        if (hintsPtr != 0) {
            var hints = new XWMHints { flags = InputHintFlag, input = 0 };
            Marshal.StructureToPtr(hints, hintsPtr, false);
            XSetWMHints(display, window, hintsPtr);
            XFree(hintsPtr);
        }

        nuint atomType = XInternAtom(display, "_NET_WM_WINDOW_TYPE", false);
        nuint atomTooltip = XInternAtom(display, "_NET_WM_WINDOW_TYPE_TOOLTIP", false);
        nuint atomAtom = XInternAtom(display, "ATOM", false);
        if (atomType != 0 && atomTooltip != 0 && atomAtom != 0) {
            XChangeProperty(display, window, atomType, atomAtom, 32, PropModeReplace, ref atomTooltip, 1);
        }
        nuint atomState = XInternAtom(display, "_NET_WM_STATE", false);
        nuint atomAbove = XInternAtom(display, "_NET_WM_STATE_ABOVE", false);
        if (atomState != 0 && atomAbove != 0 && atomAtom != 0) {
            XChangeProperty(display, window, atomState, atomAtom, 32, PropModeReplace, ref atomAbove, 1);
        }

        nint visual = XDefaultVisual(display, screen);
        surface = cairo_xlib_surface_create(display, window, visual, width, height);
        return surface != 0;
    }

    static (int X, int Y, int W, int H) ResolvePrimaryMonitor(nint dpy, nuint root, int screen)
    {
        try {
            nint ptr = XRRGetMonitors(dpy, root, 1, out int count);
            if (ptr != 0 && count > 0) {
                try {
                    int size = Marshal.SizeOf<XRRMonitorInfo>();
                    (int X, int Y, int W, int H)? firstValid = null;
                    for (int i = 0; i < count; i++) {
                        var m = Marshal.PtrToStructure<XRRMonitorInfo>(ptr + i * size);
                        if (m.width <= 0 || m.height <= 0) continue;
                        if (m.primary != 0) return (m.x, m.y, m.width, m.height);
                        firstValid ??= (m.x, m.y, m.width, m.height);
                    }
                    if (firstValid.HasValue) return firstValid.Value;
                } finally {
                    XRRFreeMonitors(ptr);
                }
            }
        } catch {
            // libXrandr missing or unsupported on this X server -> use whole screen below.
        }
        return (0, 0, XDisplayWidth(dpy, screen), XDisplayHeight(dpy, screen));
    }

    void RedrawOnThread()
    {
        if (display == 0 || surface == 0 || !mapped) return;
        nint cr = 0;
        try {
            cr = cairo_create(surface);
            if (cr == 0) return;
            drawCallback(cr);
            cairo_surface_flush(surface);
            XFlush(display);
        } catch {
        } finally {
            if (cr != 0) cairo_destroy(cr);
        }
    }

    void CleanupOnThread()
    {
        mapped = false;
        if (surface != 0) {
            try { cairo_surface_destroy(surface); } catch { }
            surface = 0;
        }
        if (window != 0 && display != 0) {
            try { XDestroyWindow(display, window); } catch { }
            window = 0;
        }
        if (display != 0) {
            try { XCloseDisplay(display); } catch { }
            display = 0;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        stopping = true;
        try { pumpThread?.Join(TimeSpan.FromMilliseconds(500)); } catch { }
    }

    // Shared Cairo/Pango drawing helpers for overlay cards.
    public static void FillRect(nint cr, double x, double y, double w, double h, double r, double g, double b)
    {
        cairo_set_source_rgb(cr, r, g, b);
        cairo_rectangle(cr, x, y, w, h);
        cairo_fill(cr);
    }

    public static void StrokeRect(nint cr, double x, double y, double w, double h, double lineWidth, double r, double g, double b)
    {
        cairo_set_source_rgb(cr, r, g, b);
        cairo_set_line_width(cr, lineWidth);
        cairo_rectangle(cr, x, y, w, h);
        cairo_stroke(cr);
    }

    public static void FillCircle(nint cr, double cx, double cy, double radius, double r, double g, double b)
    {
        cairo_set_source_rgb(cr, r, g, b);
        cairo_new_sub_path(cr);
        cairo_arc(cr, cx, cy, radius, 0.0, Math.PI * 2.0);
        cairo_close_path(cr);
        cairo_fill(cr);
    }

    public static void DrawText(
        nint cr,
        double x,
        double y,
        int widthPx,
        int maxLines,
        string font,
        double r,
        double g,
        double b,
        string text,
        bool ellipsizeStart = false)
    {
        if (string.IsNullOrEmpty(text)) return;
        nint layout = pango_cairo_create_layout(cr);
        if (layout == 0) return;
        nint desc = 0;
        try {
            desc = pango_font_description_from_string(font);
            if (desc != 0) pango_layout_set_font_description(layout, desc);
            pango_layout_set_width(layout, widthPx * PangoScale);
            pango_layout_set_wrap(layout, PangoWrapWordChar);
            pango_layout_set_height(layout, -maxLines);
            pango_layout_set_ellipsize(layout, ellipsizeStart ? PangoEllipsizeStart : PangoEllipsizeEnd);
            pango_layout_set_text(layout, text, -1);
            cairo_set_source_rgb(cr, r, g, b);
            cairo_move_to(cr, x, y);
            pango_cairo_show_layout(cr, layout);
        } finally {
            if (desc != 0) pango_font_description_free(desc);
            g_object_unref(layout);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct XSetWindowAttributes
    {
        public nuint background_pixmap;
        public nuint background_pixel;
        public nuint border_pixmap;
        public nuint border_pixel;
        public int bit_gravity;
        public int win_gravity;
        public int backing_store;
        public nuint backing_planes;
        public nuint backing_pixel;
        public int save_under;
        public nint event_mask;
        public nint do_not_propagate_mask;
        public int override_redirect;
        public nuint colormap;
        public nuint cursor;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct XWMHints
    {
        public nint flags;
        public int input;
        public int initial_state;
        public nuint icon_pixmap;
        public nuint icon_window;
        public int icon_x;
        public int icon_y;
        public nuint icon_mask;
        public nuint window_group;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct XRRMonitorInfo
    {
        public nuint name;
        public int primary;
        public int automatic;
        public int noutput;
        public int x;
        public int y;
        public int width;
        public int height;
        public int mwidth;
        public int mheight;
        public nint outputs;
    }

    [StructLayout(LayoutKind.Explicit, Size = 192)]
    struct XEvent
    {
        [FieldOffset(0)] public int type;
        [FieldOffset(56)] public int exposeCount;
        [FieldOffset(64)] public int buttonX;
        [FieldOffset(68)] public int buttonY;
    }

    const string X11Lib = "libX11.so.6";
    const string XrandrLib = "libXrandr.so.2";
    const string CairoLib = "libcairo.so.2";
    const string PangoLib = "libpango-1.0.so.0";
    const string PangoCairoLib = "libpangocairo-1.0.so.0";
    const string GObjectLib = "libgobject-2.0.so.0";

    [DllImport(X11Lib)] static extern nint XOpenDisplay([MarshalAs(UnmanagedType.LPUTF8Str)] string? name);
    [DllImport(X11Lib)] static extern int XCloseDisplay(nint dpy);
    [DllImport(X11Lib)] static extern int XDefaultScreen(nint dpy);
    [DllImport(X11Lib)] static extern nuint XDefaultRootWindow(nint dpy);
    [DllImport(X11Lib)] static extern int XDisplayWidth(nint dpy, int screen);
    [DllImport(X11Lib)] static extern int XDisplayHeight(nint dpy, int screen);
    [DllImport(X11Lib)] static extern nint XDefaultVisual(nint dpy, int screen);
    [DllImport(X11Lib)] static extern nuint XCreateSimpleWindow(nint dpy, nuint parent, int x, int y, uint w, uint h, uint bw, nuint border, nuint bg);
    [DllImport(X11Lib)] static extern int XChangeWindowAttributes(nint dpy, nuint w, nuint mask, ref XSetWindowAttributes attrs);
    [DllImport(X11Lib)] static extern int XStoreName(nint dpy, nuint w, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(X11Lib)] static extern nint XAllocWMHints();
    [DllImport(X11Lib)] static extern int XSetWMHints(nint dpy, nuint w, nint hints);
    [DllImport(X11Lib)] static extern int XFree(nint ptr);
    [DllImport(X11Lib)] static extern nuint XInternAtom(nint dpy, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, bool onlyIfExists);
    [DllImport(X11Lib)] static extern int XChangeProperty(nint dpy, nuint w, nuint property, nuint type, int format, int mode, ref nuint data, int nelements);
    [DllImport(X11Lib)] static extern int XMapRaised(nint dpy, nuint w);
    [DllImport(X11Lib)] static extern int XUnmapWindow(nint dpy, nuint w);
    [DllImport(X11Lib)] static extern int XDestroyWindow(nint dpy, nuint w);
    [DllImport(X11Lib)] static extern int XPending(nint dpy);
    [DllImport(X11Lib)] static extern int XNextEvent(nint dpy, out XEvent ev);
    [DllImport(X11Lib)] static extern int XFlush(nint dpy);

    [DllImport(XrandrLib)] static extern nint XRRGetMonitors(nint dpy, nuint window, int getActive, out int nmonitors);
    [DllImport(XrandrLib)] static extern void XRRFreeMonitors(nint monitors);

    [DllImport(CairoLib)] static extern nint cairo_xlib_surface_create(nint dpy, nuint drawable, nint visual, int width, int height);
    [DllImport(CairoLib)] static extern void cairo_surface_flush(nint surface);
    [DllImport(CairoLib)] static extern void cairo_surface_destroy(nint surface);
    [DllImport(CairoLib)] static extern nint cairo_create(nint surface);
    [DllImport(CairoLib)] static extern void cairo_destroy(nint cr);
    [DllImport(CairoLib)] static extern void cairo_set_source_rgb(nint cr, double r, double g, double b);
    [DllImport(CairoLib)] static extern void cairo_set_line_width(nint cr, double width);
    [DllImport(CairoLib)] static extern void cairo_rectangle(nint cr, double x, double y, double w, double h);
    [DllImport(CairoLib)] static extern void cairo_new_sub_path(nint cr);
    [DllImport(CairoLib)] static extern void cairo_arc(nint cr, double xc, double yc, double radius, double a1, double a2);
    [DllImport(CairoLib)] static extern void cairo_close_path(nint cr);
    [DllImport(CairoLib)] static extern void cairo_fill(nint cr);
    [DllImport(CairoLib)] static extern void cairo_stroke(nint cr);
    [DllImport(CairoLib)] static extern void cairo_move_to(nint cr, double x, double y);

    [DllImport(PangoCairoLib)] static extern nint pango_cairo_create_layout(nint cr);
    [DllImport(PangoCairoLib)] static extern void pango_cairo_show_layout(nint cr, nint layout);
    [DllImport(PangoLib)] static extern nint pango_font_description_from_string([MarshalAs(UnmanagedType.LPUTF8Str)] string desc);
    [DllImport(PangoLib)] static extern void pango_font_description_free(nint desc);
    [DllImport(PangoLib)] static extern void pango_layout_set_font_description(nint layout, nint desc);
    [DllImport(PangoLib)] static extern void pango_layout_set_width(nint layout, int width);
    [DllImport(PangoLib)] static extern void pango_layout_set_height(nint layout, int height);
    [DllImport(PangoLib)] static extern void pango_layout_set_wrap(nint layout, int wrap);
    [DllImport(PangoLib)] static extern void pango_layout_set_ellipsize(nint layout, int mode);
    [DllImport(PangoLib)] static extern void pango_layout_set_text(nint layout, [MarshalAs(UnmanagedType.LPUTF8Str)] string text, int length);
    [DllImport(GObjectLib)] static extern void g_object_unref(nint obj);
}
