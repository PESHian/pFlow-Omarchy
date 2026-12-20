using System.Diagnostics;
using PFlow.Core;

namespace PFlow.Linux.UI;

/// Hyprland/wlroots 70x22 floating recording pill backed by GTK4 + gtk4-layer-shell
/// (LAYER_OVERLAY, KEYBOARD_MODE_NONE) so it floats bottom-center and never steals keyboard focus.
public sealed class WaylandCapsuleWindow : IDisposable
{
    public const int BottomMarginPx = 28;

    readonly Gtk.Window window;
    readonly Gtk.DrawingArea canvas;
    readonly WaveMotion motion = new();
    readonly StateStore store;

    bool active;
    bool layerShellActive;
    double sweepSeconds;
    long lastTick;
    uint timerId;
    IReadOnlyList<RgbColor> capsuleStops;
    bool disposed;

    public Func<double>? AudioLevel;
    volatile bool pointerInside;
    public bool PointerInside => pointerInside;
    public event Action<int, int>? Moved;

    public bool LayerShellActive => layerShellActive;
    public bool IsVisible => window.GetVisible();

    public WaylandCapsuleWindow(Gtk.Application app, StateStore store)
    {
        this.store = store;
        capsuleStops = LinuxTheme.Resolve(store.Preferences, false).CapsuleStops;

        window = Gtk.Window.New();
        window.SetApplication(app);
        window.SetTitle("pFlow");
        window.SetDecorated(false);
        window.SetResizable(false);
        window.SetFocusable(false);
        window.SetCanFocus(false);
        window.SetHideOnClose(true);
        window.SetDefaultSize((int)Waveform.CapsuleWidth, (int)Waveform.CapsuleHeight);
        window.AddCssClass("pflow-transparent-surface");

        layerShellActive = GtkLayerShell.ConfigureOverlay(
            window.Handle.DangerousGetHandle(),
            "pflow-capsule",
            BottomMarginPx,
            GtkLayerShell.KeyboardModeNone);

        canvas = Gtk.DrawingArea.New();
        canvas.SetSizeRequest((int)Waveform.CapsuleWidth, (int)Waveform.CapsuleHeight);
        canvas.SetContentWidth((int)Waveform.CapsuleWidth);
        canvas.SetContentHeight((int)Waveform.CapsuleHeight);
        canvas.SetDrawFunc(OnDraw);

        var hover = Gtk.EventControllerMotion.New();
        hover.OnEnter += (_, _) => pointerInside = true;
        hover.OnLeave += (_, _) => pointerInside = false;
        canvas.AddController(hover);
        var drag = Gtk.GestureDrag.New();
        drag.SetButton(1);
        drag.OnDragEnd += (_, args) => {
            if (!layerShellActive || !active || (Math.Abs(args.OffsetX) < 4 && Math.Abs(args.OffsetY) < 4)) return;
            var surface = window.GetSurface();
            var monitor = surface == null ? null : window.GetDisplay().GetMonitorAtSurface(surface);
            if (monitor == null) return;
            monitor.GetGeometry(out var bounds);
            int w = Math.Max(0, bounds.Width - canvas.GetWidth());
            int h = Math.Max(0, bounds.Height - canvas.GetHeight());
            var prefs = store.Preferences;
            int x = prefs.CapsuleX < 0 ? w / 2 : (int)prefs.CapsuleX;
            int y = prefs.CapsuleY < 0 ? h - BottomMarginPx : (int)prefs.CapsuleY;
            Moved?.Invoke(Math.Clamp(x + (int)args.OffsetX, 0, w), Math.Clamp(y + (int)args.OffsetY, 0, h));
        };
        canvas.AddController(drag);
        ApplyPosition();
        window.SetChild(canvas);
    }

    public void ApplyTheme(bool systemPrefersLight)
    {
        capsuleStops = LinuxTheme.Resolve(store.Preferences, systemPrefersLight).CapsuleStops;
        canvas.QueueDraw();
    }

    public void ApplyPosition()
    {
        if (layerShellActive) GtkLayerShell.PositionCapsule(window.Handle.DangerousGetHandle(),
            (int)store.Preferences.CapsuleX, (int)store.Preferences.CapsuleY);
    }

    public void SetPhase(Phase phase)
    {
        bool wasActive = active;
        active = phase is Phase.Recording or Phase.Continuous;
        if (active && !wasActive) {
            motion.Reset();
            sweepSeconds = 0;
        }
        if (!active) pointerInside = false;
        window.SetVisible(active);
        canvas.QueueDraw();
        SyncTimer();
    }

    void SyncTimer()
    {
        bool needTimer = window.GetVisible() && active;
        if (needTimer && timerId == 0) {
            lastTick = Stopwatch.GetTimestamp();
            timerId = GLib.Functions.TimeoutAdd(0, 33, OnTick);
        } else if (!needTimer && timerId != 0) {
            GLib.Functions.SourceRemove(timerId);
            timerId = 0;
        }
    }

    bool OnTick()
    {
        if (disposed || !window.GetVisible() || !active) {
            timerId = 0;
            return false;
        }
        long now = Stopwatch.GetTimestamp();
        double dt = Stopwatch.GetElapsedTime(lastTick, now).TotalSeconds;
        lastTick = now;
        motion.Advance(active ? (AudioLevel?.Invoke() ?? 0) : 0, dt);
        sweepSeconds += Math.Clamp(dt, 0, 0.25);
        canvas.QueueDraw();
        return true;
    }

    void OnDraw(Gtk.DrawingArea area, Cairo.Context cr, int width, int height)
    {
        WaveformCairo.DrawCapsule(
            cr.Handle.DangerousGetHandle(),
            width,
            height,
            store.Preferences.Waveform,
            motion.Levels(),
            false,
            sweepSeconds,
            animate: true,
            capsuleStops);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (timerId != 0) {
            try { GLib.Functions.SourceRemove(timerId); } catch { }
            timerId = 0;
        }
        try { window.Destroy(); } catch { }
    }
}
